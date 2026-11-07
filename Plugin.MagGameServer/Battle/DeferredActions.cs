namespace Plugin.MagGameServer.Battle;

/// <summary>Work to do a moment later, in time order, when the game server's tick reaches it.</summary>
public sealed class DeferredActions
{
    private readonly List<(uint Due, Action Run)> _actions = [];

    public void Add(uint due, Action run)
    {
        lock (_actions)
            _actions.Add((due, run));
    }

    /// <summary>Runs what is due by <paramref name="now"/>. An action may add more, which waits for the next call.</summary>
    public void RunDue(uint now)
    {
        List<(uint Due, Action Run)> due;
        lock (_actions)
        {
            due = [.. _actions.Where(a => unchecked((int)(now - a.Due)) >= 0).OrderBy(a => unchecked((int)(a.Due - now)))];
            _actions.RemoveAll(due.Contains);
        }
        foreach ((_, Action run) in due)
            run();
    }
}
