using Eidet.Core.Configuration;
using Eidet.Core.Memory;
using Eidet.Core.Services;
using Eidet.Core.Signatures;

namespace Eidet.Core.Remote;

/// <summary>
/// Turns <see cref="RemoteConfig"/> and the pending-tier settings into the optional wiring on a
/// <see cref="MemoryService"/>. A bad entry (an http URL, a key that is not base64, a duplicate name) is
/// logged and skipped: one misconfigured source must not take the service down with it.
/// </summary>
public static class RemoteSetup
{
    public static void Configure(MemoryService memory, EidetConfig config, HttpClient http)
    {
        memory.PendingTtlDays = config.Memory.PendingTtlDays;
        memory.Vouching = new EchoThresholdVouchPolicy(config.Memory.VouchAfterEchoes);
        memory.Signatures = BuildVerifier(config.Remote);
        memory.Remote = BuildRemote(config.Remote, http);
    }

    public static SignatureVerifier BuildVerifier(RemoteConfig config)
    {
        var forms = new List<ICanonicalForm>();
        foreach (var f in config.CanonicalForms)
        {
            if (forms.Any(existing => string.Equals(existing.Name, f.Name, StringComparison.OrdinalIgnoreCase)))
            {
                EidetLog.Warn($"[remote] skipping canonical form '{f.Name}': duplicate name");
                continue;
            }
            try { forms.Add(new LineCanonicalForm(f.Name, f.EntryPrefix, f.EnvelopePrefix)); }
            catch (ArgumentException ex) { EidetLog.Warn($"[remote] skipping canonical form '{f.Name}': {ex.Message}"); }
        }

        var keys = new List<PinnedKey>();
        foreach (var k in config.TrustedKeys)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(k.KeyId) || string.IsNullOrWhiteSpace(k.Algorithm))
                    throw new FormatException("keyId and algorithm are required");
                if (keys.Any(existing => existing.KeyId == k.KeyId))
                    throw new FormatException("duplicate keyId");
                if (string.IsNullOrWhiteSpace(k.PublicKey))
                    throw new FormatException("publicKey is required");
                keys.Add(new PinnedKey(k.KeyId, k.Algorithm, Convert.FromBase64String(k.PublicKey)));
            }
            catch (FormatException ex) { EidetLog.Warn($"[remote] skipping trusted key '{k.KeyId}': {ex.Message}"); }
        }

        return forms.Count == 0 && keys.Count == 0 ? SignatureVerifier.None : new SignatureVerifier(forms, keys);
    }

    public static RemoteRecall? BuildRemote(RemoteConfig config, HttpClient http)
    {
        var sources = new List<IRemoteMemorySource>();
        foreach (var s in config.Sources)
        {
            try
            {
                if (!RemoteRecall.IsValidSourceName(s.Name))
                    throw new ArgumentException("name must be letters, digits, '-', '_' or '.'");
                if (sources.Any(existing => string.Equals(existing.Name, s.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("duplicate name");
                sources.Add(new HttpRemoteMemorySource(s.Name, s.Url, http, s.BearerTokenEnv));
            }
            catch (ArgumentException ex) { EidetLog.Warn($"[remote] skipping source '{s.Name}': {ex.Message}"); }
        }

        if (sources.Count == 0) return null;
        try
        {
            return new RemoteRecall(sources, TimeSpan.FromMilliseconds(Math.Max(100, config.TimeoutMs)));
        }
        catch (ArgumentException ex)
        {
            EidetLog.Warn($"[remote] remote recall disabled: {ex.Message}");
            return null;
        }
    }
}

/// <summary>The process-wide client remote sources share; per-call budgets come from <see cref="RemoteRecall.Timeout"/>.</summary>
public static class RemoteHttp
{
    public static HttpClient Client { get; } = new() { Timeout = TimeSpan.FromSeconds(30) };
}
