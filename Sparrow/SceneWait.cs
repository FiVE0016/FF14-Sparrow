namespace Sparrow;

internal enum SceneState { Ready, Streaming, Missing }
internal enum SceneStep { Navigate, Brief, Revalidate, Pause, Resume, TimedOut }

// A loading counter may pulse for a single frame during normal flight.
// Lost scene infrastructure is different: never bridge that gap.
internal sealed class SceneWait
{
    internal const int GraceMs = 80;
    internal const int GroundGraceMs = 220;
    private long since = -1, lastResume = -1, loadDebt;
    private int pauses;
    private bool paused;
    internal bool Lost { get; private set; }
    internal long Duration(long now) => since < 0 ? 0 : now - since;
    internal long Deadline => since + GraceMs;

    internal SceneStep Tick(SceneState state, long now)
    {
        if (state == SceneState.Ready && since < 0) return SceneStep.Navigate;
        if (since < 0)
        {
            long stable = now - lastResume;
            if (lastResume < 0 || stable >= 2000) { pauses = 0; loadDebt = 0; }
            else loadDebt = Math.Max(0, loadDebt - stable / 2);
            since = now;
            paused = false;
            Lost = false;
        }
        Lost |= state == SceneState.Missing;
        long elapsed = Duration(now);
        if (elapsed >= 4500 || loadDebt + elapsed >= 4500) return SceneStep.TimedOut;
        if (!paused && (state == SceneState.Missing || elapsed >= GraceMs))
        {
            paused = true;
            if (++pauses > 8) return SceneStep.TimedOut;
        }
        if (state != SceneState.Ready) return paused ? SceneStep.Pause : SceneStep.Brief;

        // Charge by duration, not frame count. A healthy interval pays back
        // short gaps, but sustained flicker still releases the provider.
        loadDebt += elapsed;
        lastResume = now;
        since = -1;
        return paused ? SceneStep.Resume : SceneStep.Revalidate;
    }
}
