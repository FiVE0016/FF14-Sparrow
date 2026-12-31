#requires -Version 7.4
# Read-only incident summary. Only selected frames are printed. No game or map data needed.
[CmdletBinding()]
param(
    [string]$Directory = (Join-Path $env:APPDATA 'XIVLauncherCN\pluginConfigs\Sparrow\Replay'),
    [ValidateRange(1,16)][int]$Recent = 1,
    [ValidateRange(1,60)][int]$Limit = 10,
    [switch]$Coordinates
)
$ErrorActionPreference='Stop'
if(!(Test-Path -LiteralPath $Directory -PathType Container)) { '暂无已保存的回放'; return }
$files=Get-ChildItem -LiteralPath $Directory -Filter 'sparrow-replay-*.sgr' -File |
    Where-Object { $_.Name -match '^sparrow-replay-[a-f0-9]{32}\.sgr$' -and $_.Length -le 2MB -and !($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
    Sort-Object LastWriteTimeUtc -Descending
$shown=0
foreach($file in $files){
    if($shown -ge $Recent){break}
    try {
        $stream=[IO.Compression.GZipStream]::new($file.OpenRead(),[IO.Compression.CompressionMode]::Decompress)
        try {
            $buffer=[byte[]]::new(8MB)
            $length=0
            while($length -lt $buffer.Length){
                $n=$stream.Read($buffer,$length,$buffer.Length-$length)
                if(!$n){break}
                $length+=$n
            }
            if($stream.ReadByte() -ge 0){throw 'size'}
            $tape=[Text.Encoding]::UTF8.GetString($buffer,0,$length)|ConvertFrom-Json -AsHashtable
        } finally { $stream.Dispose() }
        if($tape.Format -ne 1 -or !$tape.Frames.Count -or $file.BaseName -ne ('sparrow-replay-'+$tape.Id)){continue}
        $at=[DateTimeOffset]::FromUnixTimeMilliseconds($tape.UtcMs).LocalDateTime
        '{0:MM-dd HH:mm:ss}  区域 {1}  {2}  {3}  {4:F1} 秒  {5} 帧' -f $at,$tape.Zone,$tape.Source,$tape.Result,($tape.Frames[-1].Ms/1000),$tape.Frames.Count
        $events=@($tape.Frames|Where-Object { $_.Alert -or $_.Event -match '入水|泳道|旗标复核|水层|上岸|淘汰|跳跃|跳落|[上下]方平台|起跳|离地|落地|起飞|接管|受阻|加载|停止' }|Select-Object -Last $Limit)
        foreach($frame in $events){
            $point=if($Coordinates){'  XYZ {0:F2} {1:F2} {2:F2}' -f $frame.Position.X,$frame.Position.Y,$frame.Position.Z}else{''}
            $source=if($frame['Source']){$frame.Source}else{'来源未明'}
            '  +{0:F2}s  {1}  {2}  {3}{4}' -f ($frame.Ms/1000),$frame.Mode,$source,$frame.Event,$point
        }
        if(!$events.Count){'  未标记异常或跳跃事件'}
        $shown++
    }catch{Write-Warning '已略过无法读取的回放'}
}
if(!$shown){'暂无可读回放'}
