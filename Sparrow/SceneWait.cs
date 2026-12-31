namespace Sparrow;

internal enum SceneStep { Navigate, Pause, Resume, TimedOut }

// Streaming terrain can be absent briefly several times on one long flight.
// Never reuse an old movement vector while collision data is unavailable.
internal sealed class SceneWait
{
    private long since = -1, lastResume = -1;
    private int pauses;
    internal long Duration(long now) => since < 0 ? 0 : now - since;

    internal SceneStep Tick(bool ready, long now)
    {
        if (ready)
        {
            if (since < 0) return SceneStep.Navigate;
            lastResume = now;
            since = -1;
            return SceneStep.Resume;
        }
        if (since < 0)
        {
            if (lastResume < 0 || now - lastResume >= 2000) pauses = 0;
            ++pauses;
            since = now;
        }
        return Duration(now) >= 4500 || pauses > 8 ? SceneStep.TimedOut : SceneStep.Pause;
    }
}
