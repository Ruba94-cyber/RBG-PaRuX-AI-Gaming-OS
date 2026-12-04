using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveLegacyPowerPointSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-ppt-archive-search-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "knowledge.db");
    private const string Member = "training.ppt";
    private const string Archive = "lesson.zip";
    private const string SafeV9 = "archive-visible-legacy-mail-v9";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Proven_root_archive_emits_visible_bodies_with_typed_member_and_live_slide_ordinals(bool deflated)
    {
        string path = CreateArchive(OrdinaryZip(deflated));
        var document = StructuredDocumentExtractor.Extract(path);
        Assert.Equal(ArchiveExtractor.CurrentName, document.Extractor);
        Assert.False(document.Truncated);
        Assert.Collection(document.Segments,
            first => AssertSlide(first, 1, "first"),
            last => AssertSlide(last, 3, "last"),
            listing =>
            {
                Assert.Equal(Member, listing.Text);
                Assert.Null(listing.Position.Slide);
                Assert.Empty(listing.Position.ArchiveMemberPath);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Low_character_budget_never_publishes_only_the_first_visible_slide(bool deflated)
    {
        string path = CreateArchive(OrdinaryZip(deflated));
        var result = StructuredDocumentExtractor.Extract(path, new ExtractionLimits(MaxCharacters: 17));
        Assert.True(result.Truncated);
        AssertListingOnly(result);
        var complete = StructuredDocumentExtractor.Extract(path,
            new ExtractionLimits(MaxCharacters: "first".Length + "last".Length + Member.Length + 3));
        Assert.False(complete.Truncated);
        Assert.Equal(2, complete.Segments.Count(s => s.Position.Slide.HasValue));
    }

    [Fact]
    public void Cancellation_during_the_snapshot_read_does_not_publish_a_slide_or_listing()
    {
        using var cancellation = new CancellationTokenSource();
        using var input = new CancelOnRead(OrdinaryZip(), cancellation);
        var sink = new ExtractionSink(ExtractionLimits.Default, cancellation.Token);
        Assert.Throws<OperationCanceledException>(() => new ArchiveExtractor().Read(input, Archive, sink));
        Assert.Equal(0, sink.SegmentCount);
        Assert.Null(sink.Prefix);
        Assert.Empty(sink.ArchiveMemberPath);
    }

    [Theory]
    [InlineData("unsupported-visible-drawing")]
    [InlineData("compressed-unsupported-visible-drawing")]
    [InlineData("nested")]
    public void Unsupported_archive_subsets_leave_the_legacy_member_listing_only(string kind)
    {
        byte[] zip = kind switch
        {
            "unsupported-visible-drawing" => LegacyPptStoredZipMemberProofTests.WriteZip(Member,
                LegacyPptCfbStreamProofTests.MixedAuthoredContainer(unsupportedLast: true)),
            "compressed-unsupported-visible-drawing" => LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(
                Member, LegacyPptCfbStreamProofTests.MixedAuthoredContainer(unsupportedLast: true)),
            "nested" => Package("child.zip", OrdinaryZip(deflated: true)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        AssertListingOnly(StructuredDocumentExtractor.Extract(CreateArchive(zip)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Safe_v9_listing_remains_searchable_and_explicit_scan_publishes_exact_v10_slides(bool moved)
    {
        string path = CreateArchive(OrdinaryZip(deflated: true));
        string folder = Path.GetDirectoryName(path)!;
        long oldId;
        using (var seed = new KnowledgeIndex(Database, new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: 17) }))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            oldId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        SetExtractor(oldId, SafeV9);

        using var index = new KnowledgeIndex(Database);
        Assert.False(index.HasWithheldArchiveRows("chosen"));
        Assert.NotEmpty(index.GetPassages(oldId));
        Assert.Empty(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        if (moved)
        {
            string newPath = Path.Combine(folder, "moved.zip");
            File.Move(path, newPath);
            path = newPath;
        }
        var scan = await index.IndexFolderAsync("chosen", folder);
        Assert.Equal(1, scan.Indexed);
        Assert.Equal(0, scan.Renamed);
        Assert.Equal(0, scan.Removed); // A proved move replaces its prior row transactionally.
        foreach (var (term, ordinal) in new[] { ("first", 1), ("last", 3) })
        {
            var hit = Assert.Single(index.Search(term, KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(path, hit.FilePath);
            Assert.Equal(ordinal, hit.Position.Slide);
            Assert.Equal(new[] { Member }, hit.Position.ArchiveMemberPath);
        }
        Assert.Equal(ArchiveExtractor.CurrentName,
            ReadVersion(Assert.Single(index.FindFiles(Path.GetFileName(path), ["chosen"])).Id));
        Assert.Equal(1, (await index.IndexFolderAsync("chosen", folder)).Unchanged);
    }

    [Fact]
    public async Task Safe_v9_STORED_and_ordinary_small_ZIP_skip_additive_payload_work_and_stay_searchable()
    {
        string path = CreateArchive(OrdinaryZip());
        string folder = Path.GetDirectoryName(path)!;
        string generic = Path.Combine(folder, "ordinary.zip");
        File.WriteAllBytes(generic, Package("memo.txt", "ordinary meeting notes"u8.ToArray()));
        long storedId, genericId;
        using (var seed = new KnowledgeIndex(Database))
        {
            Assert.Equal(2, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            storedId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
            genericId = Assert.Single(seed.FindFiles("ordinary.zip", ["chosen"])).Id;
        }
        SetExtractor(storedId, SafeV9);
        SetExtractor(genericId, SafeV9);
        using var index = new KnowledgeIndex(Database);
        int hashes = 0;
        index.InitialHashReadForTests = _ => hashes++;
        var scan = await index.IndexFolderAsync("chosen", folder, control: new IndexControl());
        Assert.Equal(2, scan.Unchanged);
        Assert.Equal(0, hashes);
        Assert.False(index.HasWithheldArchiveRows("chosen"));
        Assert.Equal(SafeV9, ReadVersion(storedId));
        Assert.Equal(SafeV9, ReadVersion(genericId));
        Assert.Equal(1, Assert.Single(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"])).Position.Slide);
        Assert.Single(index.Search("meeting", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Safe_v9_twin_remains_searchable_after_canceled_or_changed_explicit_scan(bool cancel)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.MixedAuthoredContainer();
        byte[] before = LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(Member, deck, CompressionLevel.NoCompression);
        byte[] after = LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(Member,
            LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "fresh"), CompressionLevel.NoCompression);
        Assert.Equal(before.Length, after.Length);
        string path = CreateArchive(before);
        string folder = Path.GetDirectoryName(path)!;
        long oldId;
        using (var seed = new KnowledgeIndex(Database, new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: 17) }))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            oldId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        SetExtractor(oldId, SafeV9);
        string moved = Path.Combine(folder, "moved.zip");
        File.Move(path, moved);

        using var index = new KnowledgeIndex(Database);
        using var ct = new CancellationTokenSource();
        int reads = 0;
        index.InitialHashReadForTests = _ =>
        {
            if (++reads != 1) return;
            if (cancel) ct.Cancel();
            else File.WriteAllBytes(moved, after);
        };
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                index.IndexFolderAsync("chosen", folder, control: new IndexControl(), ct: ct.Token));
        else
        {
            var scan = await index.IndexFolderAsync("chosen", folder, control: new IndexControl(), ct: ct.Token);
            Assert.Equal(1, scan.Failed);
            Assert.Equal(0, scan.Removed);
        }
        Assert.Equal(1, reads);
        Assert.Equal(SafeV9, ReadVersion(oldId));
        Assert.NotEmpty(index.GetPassages(oldId));
        Assert.False(index.HasWithheldArchiveRows("chosen"));
        Assert.Empty(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Empty(index.Search("fresh", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
    }

    [Theory]
    [InlineData(ArchiveExtractor.PriorSafeStoredLegacyName, false, false)]
    [InlineData(ArchiveExtractor.PriorSafeDeflatedLegacyName, false, true)]
    [InlineData(ArchiveExtractor.PriorSafeDeflatedLegacyName, true, false)]
    public async Task Old_privacy_safe_listing_additively_refreshes_exactly_the_new_member_name(
        string priorVersion, bool deflated, bool moved)
    {
        const string named = "Quarterly Review v1.2 (copy).PPT";
        byte[] deck = LegacyPptCfbStreamProofTests.MixedAuthoredContainer();
        string path = CreateArchive(deflated ? LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(named, deck)
            : LegacyPptStoredZipMemberProofTests.WriteZip(named, deck));
        string folder = Path.GetDirectoryName(path)!;
        long before;
        using (var seed = new KnowledgeIndex(Database, new KnowledgeIndexOptions
        {
            Limits = new ExtractionLimits(MaxCharacters: named.Length + 1)
        }))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            before = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        SetExtractor(before, priorVersion);
        using var index = new KnowledgeIndex(Database);
        Assert.False(index.HasWithheldArchiveRows("chosen"));
        Assert.NotEmpty(index.GetPassages(before));
        Assert.Empty(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        if (moved)
        {
            string newPath = Path.Combine(folder, "moved.zip");
            File.Move(path, newPath);
            path = newPath;
        }
        var scan = await index.IndexFolderAsync("chosen", folder);
        Assert.Equal(1, scan.Indexed);
        Assert.Equal(0, scan.Removed);
        foreach (var (term, ordinal) in new[] { ("first", 1), ("last", 3) })
        {
            var hit = Assert.Single(index.Search(term, KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(path, hit.FilePath);
            Assert.Equal(ordinal, hit.Position.Slide);
            Assert.Equal(new[] { named }, hit.Position.ArchiveMemberPath);
        }
        Assert.Equal(ArchiveExtractor.CurrentName,
            ReadVersion(Assert.Single(index.FindFiles(Path.GetFileName(path), ["chosen"])).Id));
        Assert.Equal(1, (await index.IndexFolderAsync("chosen", folder)).Unchanged);
    }

    [Fact]
    public async Task Supported_v10_name_skips_payload_and_refused_or_stopped_new_name_keeps_old_safe_body()
    {
        const string named = "Quarterly Review (copy).PPT";
        string old = CreateArchive(OrdinaryZip(deflated: true));
        string folder = Path.GetDirectoryName(old)!;
        string candidate = Path.Combine(folder, "second.zip");
        File.WriteAllBytes(candidate, LegacyPptStoredZipMemberProofTests.WriteZip(named,
            LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "distinct")));
        long unchangedId, candidateId;
        using (var seed = new KnowledgeIndex(Database))
        {
            Assert.Equal(2, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            unchangedId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
            candidateId = Assert.Single(seed.FindFiles("second.zip", ["chosen"])).Id;
        }
        SetExtractor(unchangedId, ArchiveExtractor.PriorSafeDeflatedLegacyName);
        SetExtractor(candidateId, ArchiveExtractor.PriorSafeDeflatedLegacyName);
        using var index = new KnowledgeIndex(Database, new KnowledgeIndexOptions
        {
            Limits = new ExtractionLimits(MaxCharacters: named.Length + 1)
        });
        int hashes = 0;
        index.InitialHashReadForTests = _ => hashes++;
        Assert.Equal(2, (await index.IndexFolderAsync("chosen", folder, control: new IndexControl())).Unchanged);
        Assert.Equal(1, hashes);
        using var stop = new CancellationTokenSource();
        index.InitialHashReadForTests = _ => stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            index.IndexFolderAsync("chosen", folder, control: new IndexControl(), ct: stop.Token));
        Assert.Equal(ArchiveExtractor.PriorSafeDeflatedLegacyName, ReadVersion(unchangedId));
        Assert.Equal(ArchiveExtractor.PriorSafeDeflatedLegacyName, ReadVersion(candidateId));
        Assert.False(index.HasWithheldArchiveRows("chosen"));
        var hit = Assert.Single(index.Search("distinct", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(candidate, hit.FilePath);
        Assert.Equal(1, hit.Position.Slide);
        Assert.Equal(new[] { named }, hit.Position.ArchiveMemberPath);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task V11_selectively_upgrades_explicit_UTF8_scan_while_prior_ASCII_body_stays_searchable(
        bool deflated, bool moved)
    {
        const string utf8Member = "Qualità v1.2.ppt";
        const string asciiMember = "Qualita v1.2.ppt";
        string asciiPath = CreateArchive(LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(
            asciiMember, LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "untouched")));
        string folder = Path.GetDirectoryName(asciiPath)!;
        long asciiId;
        using (var seed = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            asciiId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        string utf8Path = Path.Combine(folder, "quality.zip");
        File.WriteAllBytes(utf8Path, LegacyPptUtf8RootNameProofTests.WriteZip(utf8Member, deflated));
        long utf8Id;
        using (var seed = new KnowledgeIndex(Database, new KnowledgeIndexOptions
        {
            Limits = new ExtractionLimits(MaxCharacters: utf8Member.Length + 1)
        }))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            utf8Id = Assert.Single(seed.FindFiles("quality.zip", ["chosen"])).Id;
        }
        SetExtractor(asciiId, ArchiveExtractor.PriorSafeExpandedLegacyName);
        SetExtractor(utf8Id, ArchiveExtractor.PriorSafeExpandedLegacyName);

        using var index = new KnowledgeIndex(Database);
        Assert.False(index.HasWithheldArchiveRows("chosen"));
        Assert.NotEmpty(index.GetPassages(utf8Id));
        Assert.Empty(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        AssertAsciiBodyStillTyped();

        if (moved)
        {
            string renamed = Path.Combine(folder, "renamed.zip");
            File.Move(utf8Path, renamed);
            utf8Path = renamed;
        }
        int hashes = 0;
        index.InitialHashReadForTests = _ => hashes++;
        var scan = await index.IndexFolderAsync("chosen", folder, control: new IndexControl());
        Assert.Equal(1, hashes); // The unchanged v11 ASCII filename needed no payload read.
        Assert.Equal(1, scan.Indexed);
        Assert.Equal(1, scan.Unchanged);
        Assert.Equal(0, scan.Removed);
        Assert.Equal(0, scan.Renamed);
        AssertAsciiBodyStillTyped();
        foreach (var (text, ordinal) in new[] { ("first", 1), ("last", 3) })
        {
            var hit = Assert.Single(index.Search(text, KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]),
                hit => hit.FilePath == utf8Path);
            Assert.Equal(ordinal, hit.Position.Slide);
            Assert.Equal(new[] { utf8Member }, hit.Position.ArchiveMemberPath);
        }
        Assert.Equal(ArchiveExtractor.CurrentName,
            ReadVersion(Assert.Single(index.FindFiles(Path.GetFileName(utf8Path), ["chosen"])).Id));

        void AssertAsciiBodyStillTyped()
        {
            Assert.Equal(ArchiveExtractor.PriorSafeExpandedLegacyName, ReadVersion(asciiId));
            var untouched = Assert.Single(index.Search("untouched", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(asciiPath, untouched.FilePath);
            Assert.Equal(1, untouched.Position.Slide);
            Assert.Equal(new[] { asciiMember }, untouched.Position.ArchiveMemberPath);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task V12_selectively_upgrades_DOS_members_and_does_not_rehash_the_old_valid_UNIX_member(bool deflated, bool moved)
    {
        const string unixMember = "Qualité conseil.ppt";
        const string dosMember = "Qualità v1.2.ppt";
        const string dosFileName = "fascia-dos.zip";
        string unixPath = CreateArchive(LegacyPptStoredZipMemberProofTests.WriteZip(unixMember,
            LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "untouched"), flags: 0x0800,
            nameEncoding: System.Text.Encoding.UTF8));
        string folder = Path.GetDirectoryName(unixPath)!;
        long unixId;
        using (var seed = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            unixId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        string dosPath = Path.Combine(folder, dosFileName);
        File.WriteAllBytes(dosPath, LegacyPptDosRootZipProofTests.WriteZip(dosMember, deflated, 0x20U));
        long dosId;
        using (var seed = new KnowledgeIndex(Database, new KnowledgeIndexOptions
        {
            Limits = new ExtractionLimits(MaxCharacters: dosMember.Length + 1)
        }))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            dosId = Assert.Single(seed.FindFiles(dosFileName, ["chosen"])).Id;
        }
        SetExtractor(unixId, ArchiveExtractor.PriorSafeUtf8LegacyName);
        SetExtractor(dosId, ArchiveExtractor.PriorSafeUtf8LegacyName);
        using var index = new KnowledgeIndex(Database);
        Assert.False(index.HasWithheldArchiveRows("chosen"));
        Assert.NotEmpty(index.GetPassages(dosId));
        Assert.Empty(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        AssertUnixStillVisible();

        if (moved)
        {
            string renamed = Path.Combine(folder, "dos-moved.zip");
            File.Move(dosPath, renamed);
            dosPath = renamed;
        }
        int hashes = 0;
        index.InitialHashReadForTests = _ => hashes++;
        var scan = await index.IndexFolderAsync("chosen", folder, control: new IndexControl());
        Assert.Equal(1, hashes);
        Assert.Equal(1, scan.Indexed);
        Assert.Equal(1, scan.Unchanged);
        Assert.Equal(0, scan.Removed);
        Assert.Equal(0, scan.Renamed);
        AssertUnixStillVisible();
        foreach (var (text, ordinal) in new[] { ("first", 1), ("last", 3) })
        {
            var hit = Assert.Single(index.Search(text, KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]),
                hit => hit.FilePath == dosPath);
            Assert.Equal(ordinal, hit.Position.Slide);
            Assert.Equal(new[] { dosMember }, hit.Position.ArchiveMemberPath);
        }
        Assert.Equal(ArchiveExtractor.CurrentName,
            ReadVersion(Assert.Single(index.FindFiles(Path.GetFileName(dosPath), ["chosen"])).Id));

        void AssertUnixStillVisible()
        {
            Assert.Equal(ArchiveExtractor.PriorSafeUtf8LegacyName, ReadVersion(unixId));
            var hit = Assert.Single(index.Search("untouched", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(unixPath, hit.FilePath);
            Assert.Equal(1, hit.Position.Slide);
            Assert.Equal(new[] { unixMember }, hit.Position.ArchiveMemberPath);
        }
    }

    [Fact]
    public async Task A_refused_or_canceled_DOS_refresh_retains_existing_safe_v12_text()
    {
        const string member = "Qualità (copia).ppt";
        string path = CreateArchive(LegacyPptDosRootZipProofTests.WriteZip(member, deflated: false, attributes: 0x20U));
        string folder = Path.GetDirectoryName(path)!;
        long before;
        using (var seed = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            before = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        SetExtractor(before, ArchiveExtractor.PriorSafeUtf8LegacyName);
        using var index = new KnowledgeIndex(Database, new KnowledgeIndexOptions
        {
            Limits = new ExtractionLimits(MaxCharacters: member.Length + 1)
        });
        Assert.Equal(1, (await index.IndexFolderAsync("chosen", folder)).Unchanged);

        using var stop = new CancellationTokenSource();
        index.InitialHashReadForTests = _ => stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            index.IndexFolderAsync("chosen", folder, control: new IndexControl(), ct: stop.Token));

        Assert.False(index.HasWithheldArchiveRows("chosen"));
        Assert.Equal(ArchiveExtractor.PriorSafeUtf8LegacyName, ReadVersion(before));
        var hit = Assert.Single(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(path, hit.FilePath);
        Assert.Equal(1, hit.Position.Slide);
        Assert.Equal(new[] { member }, hit.Position.ArchiveMemberPath);
    }

    [Theory]
    [InlineData(false, ArchiveExtractor.PriorAttachmentName)]
    [InlineData(true, ArchiveExtractor.PriorAttachmentName)]
    [InlineData(false, ArchiveExtractor.PriorMiniLegacySlidesName)]
    [InlineData(true, ArchiveExtractor.PriorMiniLegacySlidesName)]
    [InlineData(false, ArchiveExtractor.PriorRegularLegacySlidesName)]
    [InlineData(true, ArchiveExtractor.PriorRegularLegacySlidesName)]
    public async Task Existing_archive_row_is_withheld_until_an_explicit_scan_rebuilds_typed_bodies(
        bool moved, string priorVersion)
    {
        byte[] bytes = priorVersion is ArchiveExtractor.PriorMiniLegacySlidesName or ArchiveExtractor.PriorRegularLegacySlidesName
            ? LegacyPptStoredZipMemberProofTests.WriteZip(Member, LegacyPptCfbStreamProofTests.RegularAuthoredContainer())
            : OrdinaryZip();
        string path = CreateArchive(bytes);
        string folder = Path.GetDirectoryName(path)!;
        long id;
        var limitedOptions = new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: 17) };
        using (var seed = new KnowledgeIndex(Database, limitedOptions))
        {
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            id = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
        }
        SetExtractor(id, priorVersion);

        using (var reopened = new KnowledgeIndex(Database))
        {
            Assert.True(reopened.HasWithheldArchiveRows("chosen"));
            Assert.Empty(reopened.GetPassages(id));
            Assert.Empty(reopened.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(id, Assert.Single(reopened.FindFiles(Archive, ["chosen"])).Id);
            Assert.Equal(priorVersion, ReadVersion(id));
        }
        if (moved)
        {
            string newPath = Path.Combine(folder, "moved.zip");
            File.Move(path, newPath);
            path = newPath;
        }

        using var refreshed = new KnowledgeIndex(Database);
        var result = await refreshed.IndexFolderAsync("chosen", folder);
        Assert.Equal(1, result.Indexed);
        Assert.Equal(0, result.Renamed);
        var first = Assert.Single(refreshed.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(1, first.Position.Slide);
        Assert.Equal(new[] { Member }, first.Position.ArchiveMemberPath);
        Assert.Equal(path, first.FilePath);
        var last = Assert.Single(refreshed.Search("last", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(3, last.Position.Slide);
        Assert.Empty(refreshed.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["other"]));
        Assert.Empty(refreshed.Search("withhold", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Empty(refreshed.Search("shown", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(ArchiveExtractor.CurrentName,
            ReadVersion(Assert.Single(refreshed.FindFiles(Path.GetFileName(path), ["chosen"])).Id));
        Assert.Equal(1, (await refreshed.IndexFolderAsync("chosen", folder)).Unchanged);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_size_edit_after_initial_hash_never_publishes_text_under_a_different_digest(bool priorV6Exists)
    {
        byte[] initial = OrdinaryZip();
        byte[] edited = LegacyPptStoredZipMemberProofTests.WriteZip(Member,
            LegacyPptCfbStreamProofTests.MixedAuthoredContainer(firstText: "fresh"));
        Assert.Equal(initial.Length, edited.Length);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(initial)), Convert.ToHexString(SHA256.HashData(edited)));
        string path = CreateArchive(initial);
        string folder = Path.GetDirectoryName(path)!;
        long? priorId = null;
        if (priorV6Exists)
        {
            using var seed = new KnowledgeIndex(Database,
                new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: 17) });
            Assert.Equal(1, (await seed.IndexFolderAsync("chosen", folder)).Indexed);
            priorId = Assert.Single(seed.FindFiles(Archive, ["chosen"])).Id;
            SetExtractor(priorId.Value, ArchiveExtractor.PriorAttachmentName);
        }

        using var index = new KnowledgeIndex(Database);
        int reads = 0;
        index.InitialHashReadForTests = _ =>
        {
            if (++reads == 1) File.WriteAllBytes(path, edited);
        };
        var raced = await index.IndexFolderAsync("chosen", folder, control: new IndexControl());
        index.InitialHashReadForTests = null;
        Assert.Equal(1, reads);
        Assert.Equal(edited, File.ReadAllBytes(path));
        Assert.Equal(1, raced.Failed);
        Assert.Equal(0, raced.Indexed);
        Assert.Contains(index.Problems("chosen"), problem => problem.Kind == "changed");
        Assert.Empty(index.Search("first", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Empty(index.Search("fresh", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        if (priorId is { } retained)
        {
            Assert.Equal(ArchiveExtractor.PriorAttachmentName, ReadVersion(retained));
            Assert.True(index.HasWithheldArchiveRows("chosen"));
            Assert.Empty(index.GetPassages(retained));
        }
        else Assert.Empty(index.FindFiles(Archive, ["chosen"]));

        Assert.Equal(1, (await index.IndexFolderAsync("chosen", folder)).Indexed);
        var fresh = Assert.Single(index.Search("fresh", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(1, fresh.Position.Slide);
        Assert.Equal(new[] { Member }, fresh.Position.ArchiveMemberPath);
    }

    private static void AssertSlide(DocumentSegment segment, int ordinal, string text)
    {
        Assert.Equal(text, segment.Text);
        Assert.Equal(ordinal, segment.Position.Slide);
        Assert.Equal(Archive + "!" + Member, segment.Position.Heading);
        Assert.Equal(new[] { Member }, segment.Position.ArchiveMemberPath);
    }

    private static void AssertListingOnly(ExtractedDocument result)
    {
        Assert.Contains(Member, result.FullText);
        Assert.Contains("listed by name only", result.Note);
        Assert.DoesNotContain("first", result.FullText);
        Assert.DoesNotContain("last", result.FullText);
        Assert.DoesNotContain("withhold", result.FullText);
        Assert.All(result.Segments, segment => Assert.Null(segment.Position.Slide));
    }

    private sealed class CancelOnRead(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, Math.Min(count, 64));
            cancellation.Cancel();
            return read;
        }
    }

    private static byte[] OrdinaryZip(bool deflated = false)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.MixedAuthoredContainer();
        return deflated ? LegacyPptDeflatedZipTextProofTests.OrdinaryDeflatedZip(Member, deck)
            : LegacyPptStoredZipMemberProofTests.WriteZip(Member, deck);
    }

    private static byte[] Package(string name, byte[] payload)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open())
            entry.Write(payload);
        return stream.ToArray();
    }

    private string CreateArchive(byte[] bytes)
    {
        string directory = Path.Combine(_root, "source");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Archive);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private void SetExtractor(long id, string version)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE kn_files SET extractor=$name WHERE id=$id;";
        command.Parameters.AddWithValue("$name", version);
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private string ReadVersion(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT extractor FROM kn_files WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        return Assert.IsType<string>(command.ExecuteScalar());
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
