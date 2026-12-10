using Newtonsoft.Json;

namespace Eidet.Core.Domain;

[JsonConverter(typeof(MemoryProvenanceJsonConverter))]
public enum MemoryProvenance
{
    UserStated,
    AgentInferred,
    ToolOutput,
    Consolidation,
    Intake,
    Pack,
    System,
    Reflection,

    /// <summary>
    /// Provenance could not be established: the document predates the field, the stored value did not
    /// parse, or the write named a <c>source</c> this build does not recognize. Distinct from
    /// <see cref="AgentInferred"/> — "we don't know" is not "an agent vouched for it", and conflating
    /// the two made the safe default the insecure one (#80, STRIDE T-20).
    ///
    /// APPENDED LAST (int 8) on purpose: a legacy document that stored provenance as an integer is read
    /// back by ordinal, so inserting this value anywhere earlier would silently re-label every existing
    /// memory. It is also never emitted to a pack — see <c>MarkdownPackFormat</c> — so a foreign install
    /// applies its own default rather than inheriting our failure to establish one.
    /// Trusted no more than an imported memory; see <c>MemoryTrust.ProvenanceTrust</c>.
    /// </summary>
    Unknown,

    /// <summary>
    /// Read from a remote memory source at recall time and never stored locally (see
    /// <c>Eidet.Core.Remote.RemoteRecall</c>). Sits on the import floor like <see cref="Pack"/>: the bytes came
    /// over the wire. The one way past that floor is an established remote entry whose signature verifies
    /// against a pinned key — see <c>MemoryTrust.Explain</c>.
    ///
    /// Appended after <see cref="Unknown"/> for the same ordinal-stability reason.
    /// </summary>
    Remote,
}
