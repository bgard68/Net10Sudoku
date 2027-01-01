namespace Sudoku.Application.Services;

// How many puzzles one player may generate. The ranges are checked here so a
// mistyped setting stops the app at startup instead of removing the limit.
public sealed class PuzzleAllowanceOptions
{
    // Puzzles available at once to a player who has been idle.
    public int Burst
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1000);
            field = value;
        }
    } = 10;

    // Time to earn one more puzzle once the burst is spent.
    public TimeSpan RefillInterval
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromHours(1));
            field = value;
        }
    } = TimeSpan.FromSeconds(2);
}

// Thrown instead of generating when the allowance is spent.
public sealed class PuzzleAllowanceExceededException()
    : Exception("The puzzle allowance for this circuit is spent.");

// A token bucket, kept as earned time. Scoped like the game it guards, so it
// bounds one circuit only: a client opening many circuits gets one each. Not
// locked, because a circuit runs its events one at a time.
public sealed class PuzzleAllowance
{
    private readonly TimeProvider _clock;
    private readonly TimeSpan _cost;
    private readonly TimeSpan _full;

    private TimeSpan _credit;
    private DateTimeOffset _countedUtc;

    public PuzzleAllowance(TimeProvider clock, PuzzleAllowanceOptions options)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);

        _clock = clock;
        _cost = options.RefillInterval;
        _full = options.RefillInterval * options.Burst;
        _credit = _full;
        _countedUtc = clock.GetUtcNow();
    }

    public void Spend()
    {
        var now = _clock.GetUtcNow();
        // A wall clock can be set back; that must not cost the player credit.
        if (now > _countedUtc) _credit += now - _countedUtc;
        if (_credit > _full) _credit = _full;
        _countedUtc = now;

        if (_credit < _cost) throw new PuzzleAllowanceExceededException();
        _credit -= _cost;
    }
}
