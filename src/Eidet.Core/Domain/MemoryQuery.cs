namespace Eidet.Core.Domain;

public class MemoryQuery
{
    public string Text { get; set; } = "";
    public MemoryType? Type { get; set; }
    public Valence? Valence { get; set; }
    public FunctionalStage? Stage { get; set; }
    public List<string> Tags { get; set; } = [];
    public int Limit { get; set; } = 10;
    public bool IncludeExpired { get; set; }
    public bool CrossRepo { get; set; }
    public bool ExpandGraph { get; set; } = true;
    public bool ExpandEntities { get; set; } = true;

    /// <summary>Pins the lexical-vs-vector blend weight, bypassing the per-repo learned alpha. Null = learned/default.</summary>
    public double? AlphaOverride { get; set; }
}

public class MemorySearchResult
{
    public string Id { get; set; } = "";
    public string RepoId { get; set; } = "";
    public MemoryType Type { get; set; }
    public Valence Valence { get; set; }
    public FunctionalStage Stage { get; set; }
    public string Content { get; set; } = "";
    public string? Summary { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<string> Entities { get; set; } = [];
    public float Importance { get; set; }
    public string? OneLiner { get; set; }
    public DateTime CreatedAt { get; set; }
    public float Score { get; set; }
    public float TrustFactor { get; set; } = 1.0f;
    public float RoiFactor { get; set; } = 1.0f;
    public string? LayerSource { get; set; }
    public int AgeDays { get; set; }
    public string? StalenessWarning { get; set; }
    public bool IsSuperseded { get; set; }
    public DriftReview? Drift { get; set; }
    public MemoryProvenance Provenance { get; set; } = MemoryProvenance.Unknown;
    public bool IsQuarantined { get; set; }

    /// <summary>The memory is in the short-term, unverified tier (<see cref="MemoryEntry.Pending"/>).</summary>
    public bool IsPending { get; set; }

    /// <summary>The key id the memory's signature names, if it carries one.</summary>
    public string? SignerKeyId { get; set; }

    /// <summary>What the signature turned out to be on this read. Derived, never stored.</summary>
    public Signatures.SignatureStatus SignatureStatus { get; set; }
}
