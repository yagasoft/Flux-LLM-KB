using System.Security.Cryptography;

namespace FluxKnowledge.Application.IntegrationV1;

/// <summary>Process-local aliases only. The protected reference still goes through normal current-evidence verification.</summary>
public sealed class CorpusEvidenceHandles(TimeProvider? timeProvider = null)
{
    private const int Capacity = 8192;
    private const string Prefix = "e1.";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Queue<(string Key, long Created)> _order = new();
    private readonly Dictionary<string, string> _references = new(StringComparer.Ordinal);

    internal static bool IsHandle(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);

    internal static string NewKey() => Prefix + System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    internal string Store(string reference)
    {
        var key = NewKey();
        Register(key, reference);
        return key;
    }

    internal void Register(string key, string reference)
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            Trim(now);
            if (_order.Count == Capacity) _references.Remove(_order.Dequeue().Key);
            _references.Add(key, reference);
            _order.Enqueue((key, now));
        }
    }

    internal string Resolve(string key)
    {
        if (!IsHandle(key)) return key;
        if (key.Length != Prefix.Length + 22 || !System.Buffers.Text.Base64Url.IsValid(key.AsSpan(Prefix.Length)))
            throw new NativeOperationException("evidence-invalid");
        lock (_gate)
        {
            Trim(_clock.GetTimestamp());
            return _references.TryGetValue(key, out var reference)
                ? reference : throw new NativeOperationException("evidence-stale");
        }
    }

    private void Trim(long now)
    {
        while (_order.TryPeek(out var entry) && _clock.GetElapsedTime(entry.Created, now) >= Lifetime)
            _references.Remove(_order.Dequeue().Key);
    }
}
