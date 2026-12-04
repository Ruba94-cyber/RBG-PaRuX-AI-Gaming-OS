# Visible legacy PowerPoint slides from a bounded STORED ZIP

Implementation: 183bbcbf2563750f70b6510144e0bac6c1983493. This is narrow
Structured Knowledge indexing support, not general legacy PowerPoint import,
rendering, or full release acceptance.

- The top-level ZIP may contain a single proven regular STORED lowercase
  .ppt member of at most 64 KiB, within the limited ZIP metadata and legacy
  Compound File structures the proof understands. It requires the exact
  current slide revision and supported visible shapes. Unsupported, nested,
  compressed, ambiguous and over-limit forms stay filename-only. The
  standalone legacy reader is not changed.
- Citations retain the exact member and one-based actual slide order, not the
  opaque slide ID or the position in a visible-only filtered list. Visible
  body text cannot bypass the aggregate content budget.
- Core binds the owned proven ZIP snapshot to the indexed digest. An ordinary
  same-length edit after initial hashing does not publish mismatched text.
  Already safe v6 content is not withheld; normal authorized reindex can
  upgrade eligible ZIPs. Previously withheld v1–v5 text remains withheld.
- Integrated Linux selection: **87 PASS, 0 FAIL, 0 SKIP**. Independent
  isolated Release selection: **128 PASS, 0 FAIL**. Actual SQLite search,
  retry and ordinal 1/3 citations were exercised, not legacy Office UI,
  broader externally authored files or Windows packages. Counts overlap.

| Private evidence identity | SHA-256 |
|---|---|
| Integrated 87-test TRX | 3f494b86873ed9ca18f5132f5bd0c216bcc761227505f2350db90d0d508040f9 |
| Independent 128-test TRX | 673b971f744bbf63d262aad0db6ecad1079539171ccd3ea6b46f0fe90f464b9c |

## Additive regular-FAT support

Commit 360f234b80e246226091d2461b3eb5ffdea8ca95 extended the same
narrow subset. The main PowerPoint Document stream may now use an
ordinary regular FAT chain at or above 4,096 bytes. The smaller
Current User stream still uses MiniFAT. All streams and control
sectors must be owned, disjoint and within the existing limits.
The unused directory entry may now use the exact standard NOSTREAM
links with no other data as well as the previously accepted zero
form. See [MS-CFB 2.6.3](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-cfb/b37413bb-f3ef-4adc-b18e-29bddd62c26e).

The additive v8 extraction keeps already safe v6/v7 results eligible
and retries relevant small root ZIPs only during a normal source scan.
Insufficient budget does not remove a same-byte previously safe row.
An independently authored synthetic regular-stream ZIP was initially
listing-only; exact SQLite checks now rediscover visible slide text
at ordinals 1 and 3 without exposing the hidden text, including when
the safe previous listing moved and was rescanned.

- Integrated Linux Release selection: **172 PASS, 0 FAIL, 0 SKIP**.
- Independent linked parser selection with the last standard-directory
  change: **100 PASS, 0 FAIL, 0 SKIP**; ordinary pre-change cutoff and
  directory checks were observed separately red.
- Integrated private TRX SHA-256:
  b44a4b0127b915e3a4a4fee0edfcdd64756c50d39f8d8f745dfa3c8181ec3439.
  Independent parser TRX SHA-256:
  ba3c81d2563b44bd0901130840b76553e11aa74650fc07c69bd5485ee7e9ce01.

Ordinary Microsoft Office-authored files, interactive rendering,
external objects, compressed or nested legacy PPT, and general Office
support are not verified. The original bounded ZIP and CFB limits remain.

## Direct legacy and affected older mail/archive caches

Commit 3f024a6509575e7e2151f1e98cfd8fd3a320f8d4 replaces the permissive
standalone legacy reader with a bounded, stateless current visible proof.
Current supported standalone files return typed one-based slide positions;
others can remain findable by name without unproven text. The exact snapshot
is bound to the digest admitted by the Structured Knowledge index. Direct
reads do not stage file content.

The earlier additive treatment of archive v6–v8 covered the direct archive
member path. Older generic mail attachment readers could also index a
standalone legacy PowerPoint inside EML or MSG and inside nested mail in
archives. The current migration conservatively withholds older potentially
affected direct, mail and archive rows from search until normal authorized
reindex. Withholding does not delete cached rows or change or remove source
files; previous chat history is not rewritten. The existing desktop source
status gives the reindex notice. Classic RAG does not gain standalone .ppt
support in this change.

- Integrated managed Linux selection: **232 PASS, 0 FAIL, 0 SKIP**;
  independent exact scope: **146 PASS, 0 FAIL, 2 optional corpus SKIP**.
  These are separate overlapping selections. Linux used inert locally
  authored sources and real SQLite, not Office rendering.
- Integrated TRX SHA-256:
  71e707b746c18c5eb2c2689c2fc012d7e5f6b087db126d2c75762a7e4abb266e.
  Separate selected TRX SHA-256:
  078d0a1e69d4d4eeb5c04f3dba097baad5d984bf427f80f03fa159c110ae8a7d.
- Native Microsoft Office and broader formats, attachment depth and native
  archive containment acceptance remain open.

## 4 December: exact DEFLATE root subset

Source `9ccb52532c853718f8dba2b0aabafe3cd2190495` adds a separate classic
single-root .ppt ZIP method-8 admission. On the audited .NET 10 inflater
path only, it requires exact local/central member headers, bounded compressed
and expanded bytes (64 KiB each), an exact terminal frame, CRC and the same
current-edit visible slide proof. No alternate decoder, archive recursion,
RAR/7z enablement, or native Office rendering is implied. Unproved members,
layouts or terminal results remain existing metadata-only candidates.

Previously safe v9 content remains searchable. A normal source scan may
recognize a small canonical method-8 v9 candidate by reading at most 338
header bytes, not the payload. Then it can publish an exact typed v10
projection; unsupported, failed or canceled attempts retain prior safe
evidence where applicable. Unrelated ZIPs are not forcibly re-extracted.
Earlier privacy-withheld archive/mail versions are still withheld.

Integrated Linux Release: **126 PASS / 0 FAIL / 0 SKIP**; independent
source-linked Linux parser **70 PASS**. Integrated TRX SHA-256:
`c93def67a410dea6a1e1f2fa4a1ef4e46e8c9ecb714da081be56ef699740a4bb`.
Native Office, real user archives and Windows installer behavior NOT RUN.
