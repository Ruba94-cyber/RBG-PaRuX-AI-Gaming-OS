using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AuditLogServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-audit-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "audit-log.jsonl");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Redirected_ancestor_never_presents_or_appends_a_verified_audit(bool withExistingEvidence, bool append)
    {
        // Creating a Windows directory symlink requires Developer Mode or
        // elevation on some test hosts. The portable fixture exercises the
        // real file API on Linux without altering any system configuration.
        if (!OperatingSystem.IsLinux()) return;
        string destination = Path.Combine(_dir, "ordinary");
        string actualParent = Path.Combine(destination, "nested");
        Directory.CreateDirectory(actualParent);
        string actualLog = Path.Combine(actualParent, "audit-log.jsonl");
        if (withExistingEvidence)
            new AuditLogService(actualLog).Append("fixture", "original");
        byte[]? logBefore = withExistingEvidence ? File.ReadAllBytes(actualLog) : null;
        byte[]? headBefore = withExistingEvidence ? File.ReadAllBytes(actualLog + ".head") : null;
        string redirected = Path.Combine(_dir, "redirected");
        Directory.CreateSymbolicLink(redirected, destination);

        var service = new AuditLogService(Path.Combine(redirected, "nested", "audit-log.jsonl"));
        if (append) Assert.Throws<IOException>(() => service.Append("fixture", "new"));
        else
        {
            AuditReviewedSnapshot snapshot = service.ReviewRecent();
            Assert.False(snapshot.Verification.Intact);
            Assert.False(snapshot.Verification.Checkpointed);
            Assert.Empty(snapshot.Recent);
        }
        if (withExistingEvidence)
        {
            Assert.Equal(logBefore, File.ReadAllBytes(actualLog));
            Assert.Equal(headBefore, File.ReadAllBytes(actualLog + ".head"));
        }
        else
        {
            Assert.False(File.Exists(actualLog));
            Assert.False(File.Exists(actualLog + ".head"));
        }
    }

    [Fact]
    public void Empty_ordinary_nested_directory_remains_initializable()
    {
        string path = Path.Combine(_dir, "ordinary", "nested", "audit-log.jsonl");
        var service = new AuditLogService(path);
        Assert.True(service.Verify().Intact);
        Assert.False(service.Verify().Checkpointed);
        AuditEntry added = service.Append("fixture", "new");
        AuditReviewedSnapshot snapshot = service.ReviewRecent();
        Assert.True(snapshot.Verification.Intact);
        Assert.True(snapshot.Verification.Checkpointed);
        Assert.Equal(added.Hash, Assert.Single(snapshot.Recent).Hash);
    }

    [Fact]
    public void Bounded_rows_keep_exact_limit_and_recover_after_oversized_row()
    {
        string exact = new('a', 16_384);
        using var reader = new StringReader(exact + "\r\n" + exact + "x\rnext\nfinal");
        Assert.Equal(new string?[] { exact, null, "next", "final" },
            AuditLogService.ReadBoundedAuditLines(reader));
    }

    [Fact]
    public void Bounded_rows_ignore_oversized_blank_lines_but_not_oversized_nonblank_tail()
    {
        string spaces = new(' ', 30_000);
        using var reader = new StringReader(spaces + "\r\n\t\nnext\n" + spaces + "x");
        Assert.Equal(new string?[] { "next", null }, AuditLogService.ReadBoundedAuditLines(reader));
    }

    [Fact]
    public void Bounded_rows_handle_carriage_return_at_chunk_boundary()
    {
        string edge = new('a', 4_095);
        using var reader = new StringReader(edge + "\r\nnext\r");
        Assert.Equal(new[] { edge, "next" }, AuditLogService.ReadBoundedAuditLines(reader));
    }

    [Fact]
    public void Recent_keeps_the_bounded_newest_valid_window_without_claiming_integrity()
    {
        Directory.CreateDirectory(_dir);
        using (var writer = new StreamWriter(FilePath))
        {
            var serializer = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            string previousHash = string.Empty;
            for (int i = 1; i <= 520; i++)
            {
                var entry = new AuditEntry
                {
                    Sequence = i, TimestampUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    Action = "review", Subject = "synthetic", Detail = "ordinary row", PreviousHash = previousHash
                };
                previousHash = entry.Hash = AuditLogService.ComputeHash(entry);
                writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(entry, serializer));
                if (i == 519) writer.WriteLine("{invalid row");
            }
        }
        var log = new AuditLogService(FilePath);
        Assert.Equal(new long[] { 520, 519, 518 }, log.Recent(3).Select(row => row.Sequence));
        Assert.Equal(520, Assert.Single(log.Recent(0)).Sequence);
        Assert.Equal(Enumerable.Range(21, 500).Reverse().Select(i => (long)i),
            log.Recent(int.MaxValue).Select(row => row.Sequence));
        var verified = log.ReviewRecent(3);
        Assert.False(verified.Verification.Intact);
        Assert.Empty(verified.Recent);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc, false)]
    [InlineData(DateTimeKind.Unspecified, false)]
    [InlineData(DateTimeKind.Local, false)]
    [InlineData(DateTimeKind.Utc, true)]
    public void Optimized_hash_keeps_the_exact_legacy_wire_digest(DateTimeKind kind, bool widerThanFastPath)
    {
        var entry = new AuditEntry
        {
            Sequence = long.MaxValue,
            TimestampUtc = new DateTime(2026, 1, 2, 3, 4, 5, kind).AddTicks(1234567),
            Action = widerThanFastPath ? new string('x', 900) : "review",
            Subject = "café — " + char.ConvertFromUtf32(0x1F4D6),
            Detail = "\uD800",
            PreviousHash = new string('a', 64)
        };
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        string payload = string.Join("\n", entry.Sequence.ToString(invariant), entry.TimestampUtc.ToString("O", invariant),
            entry.Action, entry.Subject, entry.Detail, entry.PreviousHash);
        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        Assert.Equal(expected, AuditLogService.ComputeHash(entry));
    }

    [Fact]
    public void Entries_chain_together_and_the_log_verifies()
    {
        var log = new AuditLogService(FilePath);
        Assert.True(log.Verify().Intact);
        AuditEntry first = log.Append("plugin.install", "demo 1.0.0", "unsigned");
        AuditEntry second = log.Append("plugin.uninstall", "demo 1.0.0");

        Assert.Equal(1, first.Sequence);
        Assert.Equal(2, second.Sequence);
        Assert.Equal(first.Hash, second.PreviousHash);
        AuditVerification check = log.Verify();
        Assert.True(check.Intact);
        Assert.True(check.Checkpointed);
        Assert.Equal(2, check.Entries);
        Assert.Equal("plugin.uninstall", log.Recent(1)[0].Action);
    }

    [Fact]
    public void Review_returns_only_rows_checked_in_the_same_bounded_snapshot()
    {
        var log = new AuditLogService(FilePath);
        log.Append("first", "subject");
        AuditEntry second = log.Append("second", "subject");
        AuditReviewedSnapshot reviewed = log.ReviewRecent(1);
        log.Append("later", "subject");
        Assert.True(reviewed.Verification.Intact);
        Assert.True(reviewed.Verification.Checkpointed);
        Assert.Equal(2, reviewed.Verification.Entries);
        Assert.Equal(second.Hash, Assert.Single(reviewed.Recent).Hash);
        Assert.Equal(3, log.ReviewRecent(15).Verification.Entries);
    }

    [Fact]
    public void Failed_review_does_not_display_rows_as_verified_or_modify_evidence()
    {
        var log = new AuditLogService(FilePath);
        log.Append("event", "before");
        string edited = File.ReadAllText(FilePath).Replace("before", "after");
        File.WriteAllText(FilePath, edited);

        AuditReviewedSnapshot reviewed = log.ReviewRecent(10);
        Assert.False(reviewed.Verification.Intact);
        Assert.Empty(reviewed.Recent);
        Assert.Equal(edited, File.ReadAllText(FilePath));
        Assert.Single(log.Recent(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reviewed_tail_never_hides_early_invalid_rows(bool malformed)
    {
        var log = new AuditLogService(FilePath);
        log.Append("first", "old fixture");
        log.Append("second", "new fixture");
        AuditEntry latest = log.Append("third", "latest fixture");
        string[] records = File.ReadAllLines(FilePath);
        if (malformed)
            File.WriteAllLines(FilePath, new[] { "{ malformed" }.Concat(records));
        else
        {
            records[0] = records[0].Replace("old fixture", "changed fixture", StringComparison.Ordinal);
            File.WriteAllLines(FilePath, records);
        }

        Assert.Equal(latest.Hash, Assert.Single(log.Recent(1)).Hash);
        AuditReviewedSnapshot reviewed = log.ReviewRecent(1);
        Assert.False(reviewed.Verification.Intact);
        Assert.Equal(3, reviewed.Verification.Entries);
        if (malformed)
            Assert.Contains("cannot be read", reviewed.Verification.Message, StringComparison.Ordinal);
        else
            Assert.Equal(1, reviewed.Verification.FirstBrokenSequence);
        Assert.Empty(reviewed.Recent);
    }

    [Fact]
    public void Editing_a_line_is_detected_at_that_entry()
    {
        var log = new AuditLogService(FilePath);
        log.Append("a", "one");
        log.Append("b", "two");
        log.Append("c", "three");
        File.WriteAllText(FilePath, File.ReadAllText(FilePath).Replace("\"two\"", "\"2\""));

        AuditVerification check = log.Verify();
        Assert.False(check.Intact);
        Assert.Equal(2, check.FirstBrokenSequence);
    }

    [Fact]
    public void Deleting_a_middle_line_is_detected()
    {
        var log = new AuditLogService(FilePath);
        log.Append("a", "one");
        log.Append("b", "two");
        log.Append("c", "three");
        string[] lines = File.ReadAllLines(FilePath);
        File.WriteAllLines(FilePath, new[] { lines[0], lines[2] });

        Assert.False(log.Verify().Intact);
    }

    [Fact]
    public void A_damaged_line_is_reported_and_fields_are_single_line_and_bounded()
    {
        var log = new AuditLogService(FilePath);
        AuditEntry entry = log.Append("x", "line one\nline two", new string('d', 1000));
        Assert.DoesNotContain('\n', entry.Subject);
        Assert.Equal(AuditLogService.MaximumFieldLength, entry.Detail.Length);
        File.AppendAllText(FilePath, "{ not json\n");
        Assert.False(log.Verify().Intact);
        Assert.Single(log.Recent(10));
    }

    [Fact]
    public void New_fields_preserve_whole_unicode_scalars_and_match_reopened_evidence()
    {
        var log = new AuditLogService(FilePath);
        int limit = AuditLogService.MaximumFieldLength;
        string pair = char.ConvertFromUtf32(0x1F4D6);
        string almostFull = new('a', limit - 1);
        AuditEntry written = log.Append(almostFull + pair + "trailing", new string('b', limit - 2) + pair,
            " \n A\tB " + '\uD800' + " end \r");
        Assert.Equal(almostFull, written.Action);
        Assert.EndsWith(pair, written.Subject);
        Assert.Equal(limit, written.Subject.Length);
        Assert.Equal("A B \uFFFD end", written.Detail);
        var reopened = new AuditLogService(FilePath).ReviewRecent(1);
        Assert.True(reopened.Verification.Checkpointed);
        Assert.Equal(written.Detail, Assert.Single(reopened.Recent).Detail);
    }

    [Fact]
    public void Recent_is_newest_first_and_bounded()
    {
        var log = new AuditLogService(FilePath);
        for (int i = 0; i < 5; i++) log.Append("t", i.ToString());
        IReadOnlyList<AuditEntry> recent = log.Recent(3);
        Assert.Equal(new[] { "4", "3", "2" }, recent.Select(e => e.Subject));
        Assert.Single(log.Recent(0));
    }

    [Fact]
    public void Removing_the_last_line_is_detected_by_the_local_checkpoint()
    {
        var log = new AuditLogService(FilePath);
        log.Append("a", "one");
        log.Append("b", "two");
        string[] lines = File.ReadAllLines(FilePath);
        File.WriteAllLines(FilePath, new[] { lines[0] });
        Assert.False(log.Verify().Intact);
        Assert.Throws<InvalidDataException>(() => log.Append("c", "three"));
        Assert.Single(File.ReadAllLines(FilePath));
    }

    [Fact]
    public void Deleting_only_the_log_does_not_make_an_existing_checkpoint_verify_as_empty()
    {
        var log = new AuditLogService(FilePath);
        log.Append("a", "one");
        File.Delete(FilePath);
        Assert.False(log.Verify().Intact);
        Assert.Throws<InvalidDataException>(() => log.Append("b", "two"));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Crash_between_append_and_checkpoint_publication_leaves_a_valid_uncheckpointed_extension()
    {
        var log = new AuditLogService(FilePath);
        log.Append("a", "one");
        string oldHead = File.ReadAllText(FilePath + ".head");
        log.Append("b", "two");
        File.WriteAllText(FilePath + ".head", oldHead);
        var recovered = new AuditLogService(FilePath);
        Assert.True(recovered.Verify().Intact);
        Assert.False(recovered.Verify().Checkpointed);
        recovered.Append("c", "three");
        Assert.True(recovered.Verify().Checkpointed);
        Assert.Equal(3, recovered.Verify().Entries);
    }

    [Fact]
    public void Legacy_log_without_checkpoint_is_readable_and_next_append_anchors_it()
    {
        var log = new AuditLogService(FilePath);
        log.Append("a", "one");
        File.Delete(FilePath + ".head");
        Assert.True(log.Verify().Intact);
        Assert.False(log.Verify().Checkpointed);
        log.Append("b", "two");
        Assert.True(log.Verify().Checkpointed);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("quoted-sequence")]
    [InlineData("uncovered")]
    [InlineData("invalid-encoding")]
    public void Audit_entries_reject_ambiguous_or_incomplete_visible_fields(string kind)
    {
        var log = new AuditLogService(FilePath);
        log.Append("review", "fixture");
        string valid = File.ReadAllText(FilePath);
        string changed = kind switch
        {
            "duplicate" => valid.Replace("\"subject\":", "\"SUBJECT\":\"different\",\"subject\":", StringComparison.Ordinal),
            "missing" => valid.Replace("\"detail\":\"\",", "", StringComparison.Ordinal),
            "quoted-sequence" => valid.Replace("\"sequence\":1", "\"sequence\":\"1\"", StringComparison.Ordinal),
            "uncovered" => valid.Replace("\"subject\":", "\"notCovered\":\"different\",\"subject\":", StringComparison.Ordinal),
            _ => valid.Replace("\"subject\":", "\"\\uD800\":", StringComparison.Ordinal)
        };
        Assert.NotEqual(valid, changed);
        string checkpoint = File.ReadAllText(FilePath + ".head");
        File.WriteAllText(FilePath, changed);

        Assert.False(log.Verify().Intact);
        Assert.Empty(log.ReviewRecent(10).Recent);
        Assert.Throws<InvalidDataException>(() => log.Append("fixture", "next"));
        Assert.Equal(changed, File.ReadAllText(FilePath));
        Assert.Equal(checkpoint, File.ReadAllText(FilePath + ".head"));
    }

    [Fact]
    public void Audit_checkpoint_rejects_case_aliases_but_accepts_single_legacy_casing()
    {
        var log = new AuditLogService(FilePath);
        log.Append("review", "fixture");
        string path = FilePath + ".head";
        string checkpoint = File.ReadAllText(path);
        string legacy = checkpoint.Replace("\"sequence\":", "\"Sequence\":", StringComparison.Ordinal);
        Assert.NotEqual(checkpoint, legacy);
        File.WriteAllText(path, legacy);
        Assert.True(log.Verify().Checkpointed);

        string ambiguous = legacy.Replace("\"Sequence\":", "\"sequence\":100,\"Sequence\":", StringComparison.Ordinal);
        Assert.NotEqual(legacy, ambiguous);
        File.WriteAllText(path, ambiguous);
        Assert.False(log.Verify().Intact);
        Assert.Throws<System.Text.Json.JsonException>(() => log.Append("fixture", "next"));
        Assert.Equal(ambiguous, File.ReadAllText(path));
        Assert.Single(File.ReadAllLines(FilePath));
    }

    [Fact]
    public void Checkpoint_reader_caps_actual_fragmented_bytes_without_a_length_assumption()
    {
        using var exact = new FragmentedCheckpointStream(
            System.Text.Encoding.UTF8.GetBytes(new string(' ', 4096)));
        Assert.Equal(4096, AuditLogService.ReadBoundedCheckpointText(exact).Length);
        Assert.Equal(4096, exact.BytesRead);

        using var tooLong = new FragmentedCheckpointStream(
            System.Text.Encoding.UTF8.GetBytes(new string(' ', 20_000)));
        Assert.Throws<InvalidDataException>(() => AuditLogService.ReadBoundedCheckpointText(tooLong));
        Assert.Equal(4097, tooLong.BytesRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_full_size_checkpoint_keeps_legacy_encoding_and_excess_bytes_preserve_evidence(bool utf16)
    {
        var log = new AuditLogService(FilePath);
        log.Append("review", "fixture");
        string path = FilePath + ".head";
        string text = File.ReadAllText(path);
        System.Text.Encoding encoding = utf16 ? System.Text.Encoding.Unicode : new System.Text.UTF8Encoding(false);
        int spaceCount = (4096 - encoding.GetPreamble().Length - encoding.GetByteCount(text))
            / encoding.GetByteCount(" ");
        File.WriteAllText(path, text + new string(' ', spaceCount), encoding);
        Assert.Equal(4096, new FileInfo(path).Length);
        Assert.True(log.ReviewRecent(1).Verification.Checkpointed);

        using (var stream = File.OpenWrite(path))
        {
            stream.Seek(0, SeekOrigin.End);
            stream.WriteByte(0x20);
        }
        byte[] head = File.ReadAllBytes(path);
        byte[] rows = File.ReadAllBytes(FilePath);
        var rejected = log.ReviewRecent(1);
        Assert.False(rejected.Verification.Intact);
        Assert.Empty(rejected.Recent);
        Assert.Throws<InvalidDataException>(() => log.Append("fixture", "next"));
        Assert.Equal(head, File.ReadAllBytes(path));
        Assert.Equal(rows, File.ReadAllBytes(FilePath));
    }


    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Bom_marked_audit_text_refuses_malformed_bytes_instead_of_substituting_a_valid_audit_character(int choice)
    {
        var (encoding, malformed) = LegacyAuditEncoding(choice);
        var log = new AuditLogService(FilePath);
        log.Append("review", "fixture", "detail-\uFFFD-end");
        string json = File.ReadAllText(FilePath).Replace("\\uFFFD", "\uFFFD", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("detail-\uFFFD-end", json);
        File.WriteAllText(FilePath, json, encoding);
        var healthy = log.ReviewRecent(1);
        Assert.True(healthy.Verification.Checkpointed);
        Assert.Equal("detail-\uFFFD-end", Assert.Single(healthy.Recent).Detail);

        byte[] valid = File.ReadAllBytes(FilePath);
        byte[] literalReplacement = encoding.GetBytes("\uFFFD");
        int offset = valid.AsSpan().IndexOf(literalReplacement);
        Assert.True(offset >= encoding.GetPreamble().Length);
        byte[] damaged = [.. valid[..offset], .. malformed, .. valid[(offset + literalReplacement.Length)..]];
        File.WriteAllBytes(FilePath, damaged);
        string headPath = FilePath + ".head";
        byte[] checkpoint = File.ReadAllBytes(headPath);

        var rejected = log.ReviewRecent(1);
        Assert.False(rejected.Verification.Intact);
        Assert.False(rejected.Verification.Checkpointed);
        Assert.Empty(rejected.Recent);
        Assert.Throws<System.Text.DecoderFallbackException>(() => log.Append("review", "next"));
        Assert.Equal(damaged, File.ReadAllBytes(FilePath));
        Assert.Equal(checkpoint, File.ReadAllBytes(headPath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Bounded_checkpoint_decoder_accepts_a_literal_replacement_character_but_not_malformed_bom_text(int choice)
    {
        var (encoding, malformed) = LegacyAuditEncoding(choice);
        using var exact = new FragmentedCheckpointStream([..encoding.GetPreamble(), ..encoding.GetBytes("\uFFFD")]);
        Assert.Equal("\uFFFD", AuditLogService.ReadBoundedCheckpointText(exact));

        using var damaged = new FragmentedCheckpointStream([..encoding.GetPreamble(), ..malformed]);
        Assert.Throws<System.Text.DecoderFallbackException>(() => AuditLogService.ReadBoundedCheckpointText(damaged));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public void Append_keeps_verified_legacy_encoding_and_the_exact_terminator_boundary(int choice, bool terminated)
    {
        System.Text.Encoding encoding = choice == 5 ? new System.Text.UTF8Encoding(false)
            : LegacyAuditEncoding(choice).Encoding;
        var log = new AuditLogService(FilePath);
        log.Append("review", "fixture", "prior");
        string json = File.ReadAllText(FilePath).TrimEnd('\n');
        string initial = json + (terminated ? "\n" : "");
        File.WriteAllText(FilePath, initial, encoding);
        byte[] original = File.ReadAllBytes(FilePath);
        Assert.True(log.ReviewRecent(1).Verification.Checkpointed);

        log.Append("review", "fixture", "continued");
        byte[] contents = File.ReadAllBytes(FilePath);
        Assert.Equal(original, contents[..original.Length]);
        string decoded = encoding.GetString(contents.AsSpan(encoding.GetPreamble().Length));
        var lines = decoded.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal(json, lines[0]);
        Assert.StartsWith("{", lines[1]);
        Assert.Equal("", lines[2]);

        var result = log.ReviewRecent(2);
        Assert.True(result.Verification.Checkpointed);
        Assert.Equal(new[] { "continued", "prior" }, result.Recent.Select(x => x.Detail));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void A_bom_only_log_appends_the_first_row_without_a_second_bom_or_blank_line(int choice)
    {
        var (encoding, _) = LegacyAuditEncoding(choice);
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(FilePath, encoding.GetPreamble());
        var log = new AuditLogService(FilePath);
        log.Append("review", "fixture");

        byte[] contents = File.ReadAllBytes(FilePath);
        Assert.StartsWith("{", encoding.GetString(contents.AsSpan(encoding.GetPreamble().Length)));
        var snapshot = log.ReviewRecent(1);
        Assert.True(snapshot.Verification.Checkpointed);
        Assert.Single(snapshot.Recent);
    }

    private static (System.Text.Encoding Encoding, byte[] Malformed) LegacyAuditEncoding(int choice) => choice switch
    {
        0 => (new System.Text.UTF8Encoding(true), [0xFF]),
        1 => (new System.Text.UnicodeEncoding(false, true), [0x00, 0xD8]),
        2 => (new System.Text.UnicodeEncoding(true, true), [0xD8, 0x00]),
        3 => (new System.Text.UTF32Encoding(false, true), [0x00, 0xD8, 0x00, 0x00]),
        4 => (new System.Text.UTF32Encoding(true, true), [0x00, 0x00, 0xD8, 0x00]),
        _ => throw new ArgumentOutOfRangeException(nameof(choice))
    };

    private sealed class FragmentedCheckpointStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int BytesRead { get; private set; }
        public override long Length => throw new InvalidOperationException("The read is bounded independently of length.");
        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer[..Math.Min(buffer.Length, 13)]);
            BytesRead += read;
            return read;
        }
    }

    [Fact]
    public void Corrupt_checkpoint_refuses_append_without_overwriting_evidence()
    {
        var log = new AuditLogService(FilePath);
        log.Append("a", "one");
        File.WriteAllText(FilePath + ".head", "{bad");
        Assert.False(log.Verify().Intact);
        Assert.Throws<System.Text.Json.JsonException>(() => log.Append("b", "two"));
        Assert.Equal("{bad", File.ReadAllText(FilePath + ".head"));
        Assert.Single(File.ReadAllLines(FilePath));
    }
}
