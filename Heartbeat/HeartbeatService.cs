namespace Rhodes.Core.Heartbeat;

/// <summary>
/// What the home page's heartbeat row shows. The timed heartbeat is gone: Closure is woken by triggers now
/// (see Triggers/TriggerService.cs), which fills this in so the home page keeps working as it was.
/// WaitingFor says what she's waiting on, or how many triggers are watching.
/// </summary>
public sealed record HeartbeatStatus(bool Enabled, bool Running, string? WaitingFor, DateTimeOffset? LastTickAt, DateTimeOffset LastActivityAt, int IdleMinutes, int IntervalMinutes, bool AllowWeb);
