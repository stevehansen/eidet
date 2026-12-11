using Eidet.Core.Configuration;
using Eidet.Core.Memory;
using Eidet.Core.Remote;
using Eidet.Core.Services;
using Eidet.Core.Signatures;
using Eidet.Core.Tests.Services;

namespace Eidet.Core.Tests.Remote;

/// <summary>Config to wiring: defaults stay local-only, and one bad entry is skipped rather than fatal.</summary>
public class RemoteSetupTests
{
    [Fact]
    public void Default_config_is_local_only()
    {
        var svc = new MemoryService(new InMemoryEidetStore());

        RemoteSetup.Configure(svc, new EidetConfig(), new HttpClient());

        Assert.Null(svc.Remote);
        Assert.Same(SignatureVerifier.None, svc.Signatures);
        Assert.Equal(30, svc.PendingTtlDays);
        Assert.IsType<EchoThresholdVouchPolicy>(svc.Vouching);
    }

    [Fact]
    public void Bad_sources_and_keys_are_skipped_and_good_ones_kept()
    {
        var config = new RemoteConfig
        {
            Sources =
            [
                new RemoteSourceConfig { Name = "ok", Url = "https://store.example" },
                new RemoteSourceConfig { Name = "plain", Url = "http://store.example" },
                new RemoteSourceConfig { Name = "bad:name", Url = "https://store.example" },
                new RemoteSourceConfig { Name = "OK", Url = "https://other.example" },
            ],
            CanonicalForms = [new CanonicalFormConfig { Name = "f", EntryPrefix = "p/1" }, new CanonicalFormConfig { Name = "" }],
            TrustedKeys =
            [
                new TrustedKeyConfig { KeyId = "k", Algorithm = "ml-dsa-65", PublicKey = "AAEC" },
                new TrustedKeyConfig { KeyId = "bad", Algorithm = "ml-dsa-65", PublicKey = "%%%" },
            ],
        };

        var remote = RemoteSetup.BuildRemote(config, new HttpClient());
        var verifier = RemoteSetup.BuildVerifier(config);

        Assert.NotNull(remote);
        Assert.True(remote!.HasSources);
        Assert.NotSame(SignatureVerifier.None, verifier);
    }

    [Fact]
    public void Duplicate_form_names_and_missing_public_keys_are_skipped_not_thrown()
    {
        var config = new RemoteConfig
        {
            CanonicalForms =
            [
                new CanonicalFormConfig { Name = "line/1", EntryPrefix = "p/1" },
                new CanonicalFormConfig { Name = "LINE/1", EntryPrefix = "q/1" },
            ],
            TrustedKeys =
            [
                new TrustedKeyConfig { KeyId = "null", Algorithm = "ml-dsa-65", PublicKey = null! },
                new TrustedKeyConfig { KeyId = "blank", Algorithm = "ml-dsa-65", PublicKey = "  " },
            ],
        };

        var verifier = RemoteSetup.BuildVerifier(config);

        Assert.NotSame(SignatureVerifier.None, verifier);
    }
}
