namespace CardReminder.Scripts;

/// <summary>Tracks the teammate and debuff pairs already shown during the local turn.</summary>
internal sealed class ReminderTurnTracker
{
    private readonly HashSet<(ulong PlayerId, string PowerId)> _reminded = new();
    private int _round = -1;
    private int _playerTurn = -1;
    public bool PausedPlay { get; private set; }

    public void Reset()
    {
        _round = _playerTurn = -1;
        _reminded.Clear();
        PausedPlay = false;
    }

    public bool BeginTurn(int round, int playerTurn)
    {
        if (_round == round && _playerTurn == playerTurn)
        {
            return false;
        }

        Reset();
        _round = round;
        _playerTurn = playerTurn;
        return true;
    }

    public bool HasShown(ulong playerId, string powerId) => _reminded.Contains((playerId, powerId));

    public void MarkShown(IEnumerable<(ulong PlayerId, string PowerId)> opportunities, bool pausedPlay)
    {
        _reminded.UnionWith(opportunities);
        PausedPlay |= pausedPlay;
    }
}
