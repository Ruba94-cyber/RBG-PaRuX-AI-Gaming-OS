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
