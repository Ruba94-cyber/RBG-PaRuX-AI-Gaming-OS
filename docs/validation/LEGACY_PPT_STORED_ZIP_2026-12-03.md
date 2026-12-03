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
