---
title: Remote sources
nav_order: 9
---

# Remote sources, pending memories & signatures

Eidet is local-first: with the defaults below nothing changes and nothing leaves the machine. This page
covers four opt-in pieces that let Eidet sit next to an external, signed memory store:

| Piece | What it does |
|---|---|
| **Remote source** | Recall also queries an external HTTP store and merges its hits, tagged with where they came from |
| **Pending tier** | A memory stored as *pending* is unverified: downranked in recall, never in `eidet_context`, expires unless vouched for |
| **Vouch policy** | Decides, on each echo of a pending memory, whether it becomes established, stays pending, or is rejected |
| **Entry signatures** | A detached signature + signer key id stored with an entry, verified on read against keys you pin |

## Remote sources

A remote source is a read-only store queried at recall time. Its hits merge into the ranked list with
id `remote:<source>:<id>`, layer `remote:<source>`, and provenance `Remote`. Nothing is copied locally;
writes still land only in the Local layer.

- Remote stores join **cross-repo** recalls only (`cross_repo: true`, the default for `eidet_recall`), and
  are skipped for refuting-valence queries.
- A `Remote` memory sits on the **import trust floor (0.5)** and takes the non-local de-boost, like a
  pack memory. A verified signature from a pinned key lifts an *established* (non-pending) remote entry
  to full trust.
- Each source has a timeout (`remote.timeoutMs`, default 3000). A slow, failing or malformed source is
  logged and contributes nothing; local results are returned regardless.
- Recall results are **not cached** while a remote source is configured, so remote changes show up at
  once.
- **Remote memories are never part of `eidet_context`** (the wake-up block).
- Echo/fizzle on a `remote:` id is forwarded to its source.

### HTTP protocol

A source is any HTTP service implementing two endpoints under its base URL:

```
GET  {base}/search?q=<text>&limit=<n>[&type=<type>][&tag=<tag>...]
→ 200 { "memories": [ {
        "id": "abc", "type": "insight", "content": "…", "tags": ["…"],
        "score": 0.83, "pending": false, "createdAt": "2026-01-01T00:00:00Z",
        "author": "…",
        "signature": { "algorithm": "ML-DSA-65", "keyId": "…", "value": "<base64>",
                       "form": "<canonical form name>", "sources": ["…"] } } ] }

POST {base}/feedback
     { "id": "abc", "used": true, "reason": "helpful", "sessionId": "…" }
```

- `score` is clamped to `[0, 1]`; `type`/`tag` filters are re-applied client-side.
- Only the query text, limit and filters are sent. Repository paths are never sent.
- The URL must be `https`, except on loopback (`localhost`, `127.0.0.1`, `[::1]`).
- Responses over 1 MB are refused.
- An optional bearer token is read from the environment variable named in `bearerTokenEnv`; the token
  itself is never stored in the config file.

A store whose own API looks different (for example one that requires signed requests) is put behind a
small adapter that speaks this protocol. To plug in a non-HTTP source from code, implement
`IRemoteMemorySource` and assign `MemoryService.Remote`.

## Pending memories

Store with `pending: true` (MCP `eidet_store`, REST, SDK) to mark a memory unverified:

- recall multiplies its score by **0.3** and labels it `pending`;
- it is excluded from `eidet_context`, from the established corpus that export, consolidation, dedup and
  reflection read, and from the per-type counts;
- it expires after `memory.pendingTtlDays` (default 30) unless vouched for.

An operator edit of a pending memory produces an established memory (the edit is itself the vouch).

## Vouch policy

Each **echo** (`eidet_feedback` with `used: true`) of a pending memory asks the vouch policy
(`IVouchPolicy`) for a verdict:

| Verdict | Effect |
|---|---|
| `Keep` | Stays pending |
| `Vouch` | Becomes established: pending flag and expiry cleared; the policy may attach a signature |
| `Reject` | Forgotten, with the policy's reason in the audit trail |

The built-in policy vouches once a pending memory reaches `memory.vouchAfterEchoes` echoes (default 3;
`0` never vouches). Fizzles never consult the policy. A throwing policy counts as `Keep`. Pass a
`sessionId` to `eidet_feedback` so an external policy can tell repeat echoes from one session apart.

To let an external system decide, implement `IVouchPolicy` and assign `MemoryService.Vouching`.

## Entry signatures

An entry may carry a detached signature: `algorithm`, `keyId`, base64 `value`, the name of the
canonical `form` that was signed, and the `sources` the signer bound into it. Eidet never fetches keys:
a signature is checked only against keys pinned in config, and the result is shown in recall as
`signed=<keyId>(valid|invalid|unverifiable)`.

| Status | Meaning |
|---|---|
| `valid` | Verified against a pinned key with the named form |
| `invalid` | Pinned key found, but the signature does not match (or the key's algorithm differs) |
| `unverifiable` | Unknown key, unknown form, or unsupported algorithm on this platform |

Supported algorithms: `ML-DSA-44`, `ML-DSA-65`, `ML-DSA-87` (in-box .NET; need OS support). Public keys
are base64 DER SubjectPublicKeyInfo.

### Canonical forms

A *line canonical form* signs

```
entry  = "<entryPrefix>\n<type>\n<tags>\n<sources>\n<content>"
```

where `tags` and `sources` are trimmed, lower-cased, de-duplicated, ordinally sorted and joined with
`,`. Without an `envelopePrefix` the entry bytes are signed directly; with one, the signed message is
`"<envelopePrefix>\n" + hex(SHA-256(entry))`. Other formats plug in through `ICanonicalForm`.

## Configuration

```json
{
  "memory": {
    "pendingTtlDays": 30,
    "vouchAfterEchoes": 3
  },
  "remote": {
    "timeoutMs": 3000,
    "sources": [
      { "name": "team", "url": "https://memory.example.com/api", "bearerTokenEnv": "TEAM_MEMORY_TOKEN" }
    ],
    "canonicalForms": [
      { "name": "line/1", "entryPrefix": "example-memory/1", "envelopePrefix": "example-note/1" }
    ],
    "trustedKeys": [
      { "keyId": "writer-1", "algorithm": "ML-DSA-65", "publicKey": "<base64 SPKI>" }
    ]
  }
}
```

Source names must match `^[A-Za-z0-9._-]+$` and be unique. A malformed source, form or key is skipped
with a warning at startup rather than failing the service.
