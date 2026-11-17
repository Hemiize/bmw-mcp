using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace BmwMcp.Core;

[JsonConverter(typeof(JsonStringEnumConverter<WriteMode>))]
public enum WriteMode { Confirmed, Automatic }

/// <summary>
/// Confirmed mode (default): every write needs the user's yes. Automatic mode: writes run without asking,
/// but only after the user approved switching to it, only for a limited time, and never for flashing.
/// </summary>
public sealed class ModeManager(SafetySettings settings)
{
    private readonly ConcurrentDictionary<string, PendingWrite> _pending = new();
    private DateTimeOffset? _autoUntil;
    private string? _autoReason;

    public WriteMode Mode => _autoUntil is { } t && t > DateTimeOffset.Now ? WriteMode.Automatic : WriteMode.Confirmed;
    public DateTimeOffset? AutomaticUntil => Mode == WriteMode.Automatic ? _autoUntil : null;
    public string? AutomaticReason => Mode == WriteMode.Automatic ? _autoReason : null;

    public DateTimeOffset EnableAutomatic(int minutes, string reason)
    {
        minutes = Math.Clamp(minutes, 1, settings.AutomaticModeMaxMinutes);
        _autoUntil = DateTimeOffset.Now.AddMinutes(minutes);
        _autoReason = reason;
        return _autoUntil.Value;
    }

    public void SetConfirmed()
    {
        _autoUntil = null;
        _autoReason = null;
    }

    /// <summary>Does this write still need the user's approval?</summary>
    public bool NeedsApproval(JobClass cls) => cls == JobClass.Flash || Mode != WriteMode.Automatic;

    public PendingWrite AddPending(WritePlan plan) => Add(plan, null, null);

    /// <summary>A pending request to switch to automatic mode, for clients without elicitation.</summary>
    public PendingWrite AddPendingMode(int minutes, string reason) => Add(null, minutes, reason);

    private PendingWrite Add(WritePlan? plan, int? minutes, string? reason)
    {
        foreach (var kv in _pending.Where(kv => kv.Value.Expires < DateTimeOffset.Now)) _pending.TryRemove(kv.Key, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        var p = new PendingWrite(token, plan, minutes, reason, DateTimeOffset.Now.AddMinutes(settings.ConfirmTokenMinutes));
        _pending[token] = p;
        return p;
    }

    public PendingWrite? TakePending(string token)
    {
        if (!_pending.TryRemove(token.Trim().ToUpperInvariant(), out var p)) return null;
        return p.Expires < DateTimeOffset.Now ? null : p;
    }
}

public sealed record PendingWrite(string Token, WritePlan? Plan, int? AutoMinutes, string? AutoReason, DateTimeOffset Expires);
