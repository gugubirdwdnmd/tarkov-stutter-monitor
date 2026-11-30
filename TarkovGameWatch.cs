sealed class GameWatch
{
    private bool pausedUntilExit;
    private int missing;
    private int recordedPid;

    public bool ShouldStart(int gamePid)
    {
        if (gamePid == 0) pausedUntilExit = false;
        return gamePid > 0 && !pausedUntilExit;
    }

    public void Begin(int gamePid)
    {
        recordedPid = gamePid;
        missing = 0;
    }

    public bool HasEnded(int gamePid)
    {
        if (gamePid > 0)
        {
            if (recordedPid == 0) recordedPid = gamePid;
            if (gamePid != recordedPid) return true;
            missing = 0;
        }
        else if (recordedPid != 0) missing++;
        return missing >= 2;
    }

    public void StopByUser(int gamePid) { pausedUntilExit = gamePid > 0; }
}
