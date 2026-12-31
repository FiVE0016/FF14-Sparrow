using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace Sparrow;

// One short-lived worker owns the files. Framework calls only enqueue frozen
// tapes, replacing pending checkpoints for the same journey.
internal sealed class ReplayArchive(string directory) : IDisposable
{
    private const string Prefix = "sparrow-replay-", Suffix = ".sgr";
    private const int Capacity = 16, ReservedFaults = 8;
    private const int MaxJson = 8 * 1024 * 1024, MaxPacked = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true, MaxDepth = 32 };
    private readonly object gate = new();
    private readonly List<ReplayTape> pending = [];
    private TaskCompletionSource<ReplayTape[]>? request;
    private bool running, closed;
    private volatile string? error;
    internal string? Error => error;

    internal void Save(ReplayTape tape)
    {
        lock (gate)
        {
            if (closed) return;
            if (!Guid.TryParseExact(tape.Id,"N",out _)) { error = "回放编号无效"; return; }
            int previous = pending.FindIndex(p => string.Equals(p.Id,tape.Id,StringComparison.OrdinalIgnoreCase));
            if (previous >= 0) pending.RemoveAt(previous);
            if (pending.Count == Capacity)
            {
                int oldest = pending.FindIndex(p => !p.Fault);
                pending.RemoveAt(oldest < 0 || pending.Count(p => p.Fault) > ReservedFaults ? 0 : oldest);
                error = "回放待写队列已满，已保留近期记录";
            }
            pending.Add(tape);
            Schedule();
        }
    }

    internal Task<ReplayTape[]> LoadAsync()
    {
        lock (gate)
        {
            if (closed) return Task.FromResult(Array.Empty<ReplayTape>());
            request ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            Schedule();
            return request.Task;
        }
    }

    private void Schedule()
    {
        if (running) return;
        running = true;
        _ = Task.Run(Drain);
    }

    private void Drain()
    {
        while (true)
        {
            ReplayTape[] batch;
            TaskCompletionSource<ReplayTape[]>? read;
            lock (gate)
            {
                if (pending.Count==0 && request==null) { running=false; return; }
                batch = pending.ToArray();
                pending.Clear();
                read = request;
                request = null;
            }
            ReplayTape[] history = [];
            string? problem = null;
            try
            {
                if (batch.Length != 0) Directory.CreateDirectory(directory);
                foreach (var tape in batch)
                {
                    try { Write(tape); }
                    catch (Exception) { problem = "部分回放未能保存"; }
                }
                if (Directory.Exists(directory)) history = Rotate(read != null,ref problem);
            }
            catch (Exception) { problem = "回放目录读写失败"; }
            finally
            {
                error = problem;
                read?.TrySetResult(history);
            }
        }
    }

    private void Write(ReplayTape tape)
    {
        string path = Path.Combine(directory,Prefix + tape.Id.ToLowerInvariant() + Suffix);
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] bytes = ArrayPool<byte>.Shared.Rent(MaxJson);
        try
        {
            // A non-expandable buffer also bounds serialization before compression.
            using var json = new MemoryStream(bytes,0,MaxJson,true);
            json.SetLength(0);
            JsonSerializer.Serialize(json,tape,Json);
            using (var stream = new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                using (var zip = new GZipStream(stream,CompressionLevel.Fastest,true))
                    zip.Write(bytes,0,(int)json.Length);
                if (stream.Length > MaxPacked) throw new InvalidDataException();
                stream.Flush(true);
            }
            File.Move(staging,path,true);
            var info = new FileInfo(path);
            headers[info.Name] = new(info.Length,info.LastWriteTimeUtc.Ticks,tape.UtcMs,tape.Fault);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes,clearArray:true);
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private readonly record struct Header(long Length,long Modified,long UtcMs,bool Fault);
    private readonly Dictionary<string,Header> headers = new(StringComparer.OrdinalIgnoreCase);

    private static bool Own(FileInfo file) =>
        file.Name.Length == Prefix.Length+32+Suffix.Length &&
        file.Name.StartsWith(Prefix,StringComparison.Ordinal) &&
        file.Name.EndsWith(Suffix,StringComparison.Ordinal) &&
        Guid.TryParseExact(file.Name.AsSpan(Prefix.Length,32),"N",out _) &&
        (file.Attributes & FileAttributes.ReparsePoint) == 0;

    private ReplayTape[] Rotate(bool load,ref string? problem)
    {
        var files = new DirectoryInfo(directory).EnumerateFiles(Prefix+"*"+Suffix)
            .Where(Own).Take(Capacity*4).ToArray();
        var live = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string key in headers.Keys.Where(k => !live.Contains(k)).ToArray()) headers.Remove(key);
        if (!load && files.Length<=Capacity) return [];

        List<(FileInfo File,Header Meta)> ranked = [];
        foreach (var file in files)
        {
            try
            {
                if (!headers.TryGetValue(file.Name,out var meta) ||
                    meta.Length != file.Length || meta.Modified != file.LastWriteTimeUtc.Ticks)
                {
                    var tape = Read(file);
                    headers[file.Name] = meta = new(file.Length,file.LastWriteTimeUtc.Ticks,tape.UtcMs,tape.Fault);
                }
                ranked.Add((file,meta));
            }
            catch (Exception) { problem = "已跳过损坏或不可读的回放"; }
        }

        // Reserve half the slots for faults; the remaining slots are newest
        // first regardless of outcome. Corrupt files never evict valid tapes.
        var recent = ranked.OrderByDescending(r => r.Meta.UtcMs).ToArray();
        var keep = recent.Where(r => r.Meta.Fault).Take(ReservedFaults).Select(r => r.File).ToHashSet();
        foreach (var row in recent)
            if (keep.Count < Capacity) keep.Add(row.File);
        if (files.Length > Capacity)
        {
            foreach (var file in ranked.Select(r=>r.File).Where(f => !keep.Contains(f)))
            {
                try { file.Delete(); headers.Remove(file.Name); }
                catch (Exception) { problem = "部分旧回放未能清理"; }
            }
        }
        if (!load) return [];
        List<ReplayTape> history = [];
        foreach (var row in recent.Where(r => keep.Contains(r.File)))
        {
            try { history.Add(Read(row.File)); }
            catch (Exception) { problem = "已跳过损坏或不可读的回放"; }
        }
        return history.OrderByDescending(t => t.UtcMs).ToArray();
    }

    private static ReplayTape Read(FileInfo file)
    {
        using var stream = file.Open(FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
        if (stream.Length is < 18 or > MaxPacked) throw new InvalidDataException();
        // Verify the gzip trailer against the decoded size. Never allocate
        // based on an unchecked length or expand an unbounded compressed file.
        Span<byte> tail = stackalloc byte[4];
        stream.Position = stream.Length-4;
        stream.ReadExactly(tail);
        int length = BinaryPrimitives.ReadInt32LittleEndian(tail);
        if (length is <= 0 or > MaxJson) throw new InvalidDataException();
        stream.Position = 0;
        using var zip = new GZipStream(stream,CompressionMode.Decompress);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            zip.ReadExactly(bytes.AsSpan(0,length));
            if (zip.ReadByte()!=-1) throw new InvalidDataException();
            var tape = JsonSerializer.Deserialize<ReplayTape>(bytes.AsSpan(0,length),Json);
            if (tape == null || !tape.Usable() || !string.Equals(tape.Id,file.Name.Substring(Prefix.Length,32),
                    StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            return tape;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes,clearArray:true); }
    }

    // Already queued checkpoints drain in the background, including a pending
    // history request. Never wait for disk IO on the game's framework thread.
    public void Dispose()
    {
        lock (gate) closed=true;
    }
}
