using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OfficeConnectedTextFormatsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-office-formats-");
    private readonly DateTimeOffset _stamp = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void Connected_reader_projects_real_pdf_and_rtf_text_from_the_held_file_only()
    {
        var folder = _root.CreateSubdirectory("Local Reports").FullName;
        string pdf = Path.Combine(folder, "Text Report.PDF");
        WritePdf(pdf, ["  Quarterly text layer  "]);
        string rich = Path.Combine(folder, "Café Report.rtf");
        File.WriteAllText(rich, "{\\rtf1\\ansi\\uc1 R\\u233?sum\\u233? \\par {\\*\\hidden ignored destination} RTF text }",
            Encoding.ASCII);
        File.WriteAllText(Path.Combine(folder, "~$Temporary.rtf"), "{\\rtf1 This should not appear}");
        File.WriteAllText(Path.Combine(folder, "Unadmitted.txt"), "not Office connector text");

        foreach (string source in new[] { "office-documents", "onedrive-documents" })
        {
            var results = OfficeDocumentReader.Read(source, folder, DesktopReadLimits.Default, heldRead: HoldSynthetic).ToArray();
            Assert.Equal(2, results.Length);
            var report = Assert.Single(results, row => row.Location == pdf);
            Assert.Equal("Quarterly text layer", report.Body);
            Assert.Equal("PDF", report.Subtitle);
            Assert.Equal(_stamp, report.Timestamp);
            var rtf = Assert.Single(results, row => row.Location == rich);
            Assert.Equal("Résumé\nRTF text", rtf.Body);
            Assert.Equal("Rich text document", rtf.Subtitle);
            Assert.All(results, row => { Assert.Equal(source, row.SourceId); Assert.Equal(DesktopItem.KindDocument, row.Kind); });
        }
    }

    [Fact]
    public void Preview_and_aggregate_use_the_same_current_connected_scope()
    {
        const string office = "office-documents";
        string saved = _root.CreateSubdirectory("store").FullName;
        string folder = _root.CreateSubdirectory("reviewed").FullName;
        string other = _root.CreateSubdirectory("unrelated").FullName;
        WritePdf(Path.Combine(folder, "Text Report.pdf"), ["Synthetic declared text layer"]);
        File.WriteAllText(Path.Combine(folder, "Local Report.rtf"), "{\\rtf1 Synthetic RTF}");
        File.WriteAllText(Path.Combine(other, "Other.rtf"), "{\\rtf1 not consented}");

        int opened = 0;
        var service = new DesktopIntegrationService(saved, (root, path, limit, ct, project) =>
        {
            Assert.Equal(folder, root);
            opened++;
            return HoldSynthetic(root, path, limit, ct, project);
        });
        Assert.Empty(service.ReadAllConnected());
        Assert.Equal(0, opened);

        Guid reviewed = service.Connect(office, folder).SelectionRevision!.Value;
        var preview = service.ReadReviewedSelection(office, reviewed, DesktopReadLimits.Default);
        Assert.Equal(new[] { "Synthetic RTF", "Synthetic declared text layer" }, preview.Select(row => row.Body).Order(StringComparer.Ordinal).ToArray());
        var aggregate = service.ReadAllConnected(kind: "documents");
        Assert.Equal(preview.OrderBy(row => row.Title), aggregate.OrderBy(row => row.Title));
        Assert.Equal(4, opened);

        Assert.NotNull(service.SetReadsPaused(office, reviewed, paused: true));
        Assert.Throws<InvalidOperationException>(() => service.ReadReviewedSelection(office, reviewed, DesktopReadLimits.Default));
        Assert.Empty(service.ReadAllConnected());
        Assert.Equal(4, opened);
        Guid successor = service.Connect(office, folder).SelectionRevision!.Value;
        Assert.NotEqual(reviewed, successor);
        Assert.Throws<InvalidOperationException>(() => service.ReadReviewedSelection(office, reviewed, DesktopReadLimits.Default));
        Assert.Equal(4, opened);
        Assert.Equal(2, service.ReadReviewedSelection(office, successor, DesktopReadLimits.Default).Count);
        Assert.Equal(6, opened);
    }

    [Theory]
    [InlineData("desktop", false, 200)]
    [InlineData("desktop", true, 409)]
    [InlineData("web-ui:fixture", false, 403)]
    [InlineData("paired:fixture", false, 403)]
    [InlineData("desktop", false, 499)]
    public async Task Existing_owner_preview_receipt_contains_only_current_connected_pdf_and_rtf_text(
        string principal, bool reselected, int status)
    {
        const string office = "office-documents";
        string saved = _root.CreateSubdirectory("store").FullName;
        string folder = _root.CreateSubdirectory("reviewed").FullName;
        WritePdf(Path.Combine(folder, "Text Report.pdf"), ["Synthetic declared text layer"]);
        File.WriteAllText(Path.Combine(folder, "Local Report.rtf"), "{\\rtf1 Synthetic RTF}");

        using var cancel = new CancellationTokenSource();
        int opened = 0;
        var service = new DesktopIntegrationService(saved, (root, path, limit, ct, project) =>
        {
            opened++;
            if (status == 499) cancel.Cancel();
            return HoldSynthetic(root, path, limit, ct, project);
        });
        Guid revision = service.Connect(office, folder).SelectionRevision!.Value;
        if (reselected) service.Connect(office, folder);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(service);
        await using var app = builder.Build();
        AppConnectorDiscoveryEndpoints.MapAppConnectorDiscovery(app);
        RouteEndpoint route = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == LocalSourcePreviewReceipt.Route);

        var ctx = new DefaultHttpContext { RequestServices = app.Services };
        using var response = new MemoryStream();
        ctx.Response.Body = response;
        ctx.RequestAborted = cancel.Token;
        ctx.Items["PaRuXOwner"] = principal;
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Path = LocalSourcePreviewReceipt.Route.Replace("{id}", office, StringComparison.Ordinal);
        ctx.Request.RouteValues["id"] = office;
        ctx.Request.QueryString = new QueryString($"?revision={revision:D}&limit=2");
        await route.RequestDelegate!(ctx);
        Assert.Equal(status, ctx.Response.StatusCode);
        Assert.Equal(status == 200 ? 2 : status == 499 ? 1 : 0, opened);
        string json = Encoding.UTF8.GetString(response.ToArray());
        if (status == 200)
        {
            var receipt = JsonSerializer.Deserialize<LocalSourcePreviewReceipt>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.True(receipt!.Matches(office, revision));
            Assert.Equal(new[] { "Synthetic RTF", "Synthetic declared text layer" },
                receipt.Items.Select(x => x.Excerpt).Order(StringComparer.Ordinal).ToArray());
            Assert.All(receipt.Items, row => Assert.StartsWith(folder + Path.DirectorySeparatorChar, row.Location));
        }
        else
            Assert.DoesNotContain("Synthetic", json);
    }

    [Fact]
    public void No_text_layer_wrong_format_corruption_unconfirmed_hold_or_missing_folder_never_fall_back()
    {
        string empty = Path.Combine(_root.FullName, "No Text.pdf");
        WritePdf(empty, [""]);
        File.WriteAllText(Path.Combine(_root.FullName, "Wrong.pdf"), "some ordinary plain text");
        File.WriteAllText(Path.Combine(_root.FullName, "Corrupt.pdf"), "%PDF-1.4\nbroken object");
        File.WriteAllText(Path.Combine(_root.FullName, "Wrong.rtf"), "some ordinary plain text");
        File.WriteAllText(Path.Combine(_root.FullName, "Corrupt.rtf"), "{\\rtf1 invalid \\'x}");
        File.WriteAllText(Path.Combine(_root.FullName, "Incomplete.rtf"), "{\\rtf1 incomplete input");
        File.WriteAllText(Path.Combine(_root.FullName, "Unrelated Tail.rtf"), "{\\rtf1 valid root} unwanted text");
        File.WriteAllText(Path.Combine(_root.FullName, "No Version.rtf"), "{\\rtf not a valid RTF control version}");
        File.WriteAllText(Path.Combine(_root.FullName, "Only Formatting.rtf"), "{\\rtf1\\par  }");
        File.WriteAllText(Path.Combine(_root.FullName, "Unknown Hold.rtf"), "{\\rtf1 not admitted by the holder}");
        int attempts = 0;
        var results = OfficeDocumentReader.Read("office-documents", _root.FullName, DesktopReadLimits.Default,
            heldRead: (root, path, limit, ct, project) =>
            {
                attempts++;
                return Path.GetFileName(path) == "Unknown Hold.rtf" ? null : HoldSynthetic(root, path, limit, ct, project);
            });
        Assert.Empty(results);
        Assert.Equal(10, attempts);
        Assert.Empty(OfficeDocumentReader.Read("office-documents", Path.Combine(_root.FullName, "absent"),
            DesktopReadLimits.Default, heldRead: (_, _, _, _, _) => throw new InvalidOperationException()));
        if (!OperatingSystem.IsWindows())
            Assert.Empty(OfficeDocumentReader.Read("office-documents", _root.FullName, DesktopReadLimits.Default));
    }

    [Fact]
    public void Connector_byte_body_page_and_cancellation_gates_are_honest()
    {
        string pdf = Path.Combine(_root.FullName, "Bound.pdf");
        WritePdf(pdf, new[] { "First page" }.Concat(Enumerable.Repeat("", 128)).ToArray());
        var rtfPath = Path.Combine(_root.FullName, "Bound.rtf");
        File.WriteAllText(rtfPath, "{\\rtf1 Long rich text for a length ceiling}");
        var bodies = OfficeDocumentReader.Read("office-documents", _root.FullName, new(MaxBodyCharacters: 11),
            heldRead: HoldSynthetic).ToArray();
        var cappedPdf = Assert.Single(bodies, row => row.Location == pdf);
        Assert.Equal("First page…", cappedPdf.Body);
        Assert.Equal("PDF (text excerpt; up to 128 pages)", cappedPdf.Subtitle);
        Assert.Equal("Long rich t…", Assert.Single(bodies, row => row.Location == rtfPath).Body);
        Assert.Empty(OfficeDocumentReader.Read("office-documents", _root.FullName, new(MaxFileBytes: 4),
            heldRead: HoldSynthetic));
        Assert.Single(OfficeDocumentReader.Read("office-documents", _root.FullName, new(MaxItems: 1),
            heldRead: HoldSynthetic));
        using var cts = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => OfficeDocumentReader.Read("office-documents", _root.FullName,
            DesktopReadLimits.Default, cts.Token, (root, path, limit, ct, project) =>
            { cts.Cancel(); return HoldSynthetic(root, path, limit, ct, project); }).ToArray());
    }

    [Fact]
    public async Task Existing_document_tool_reads_and_cancels_the_same_connected_pdf_and_rtf()
    {
        const string office = "office-documents";
        string saved = _root.CreateSubdirectory("store").FullName;
        string folder = _root.CreateSubdirectory("reviewed").FullName;
        string text = Path.Combine(folder, "Text Report.pdf");
        WritePdf(text, ["Synthetic quarterly evidence"]);
        string rich = Path.Combine(folder, "Local Report.rtf");
        File.WriteAllText(rich, "{\\rtf1 Synthetic quarterly notes}");
        using var cancel = new CancellationTokenSource();
        bool stop = false;
        int opened = 0;
        var service = new DesktopIntegrationService(saved, (root, path, limit, ct, project) =>
        {
            Assert.Equal(folder, root);
            opened++;
            if (stop) cancel.Cancel();
            return HoldSynthetic(root, path, limit, ct, project);
        });
        Guid revision = service.Connect(office, folder).SelectionRevision!.Value;
        var tools = new DesktopIntegrationTools(service);

        string matches = await tools.CallAsync(DesktopIntegrationTools.SearchToolName,
            JsonSerializer.Serialize(new { query = "quarterly", kind = "documents" }), default);
        Assert.Contains("Synthetic quarterly evidence", matches);
        Assert.Contains("Synthetic quarterly notes", matches);
        Assert.Equal(2, opened);

        string exact = await tools.CallAsync(DesktopIntegrationTools.ReadToolName, JsonSerializer.Serialize(new { location = rich }), default);
        Assert.Contains("Synthetic quarterly notes", exact);
        Assert.DoesNotContain("Synthetic quarterly evidence", exact);
        Assert.Equal(4, opened);

        stop = true;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await tools.CallAsync(
            DesktopIntegrationTools.SearchToolName, JsonSerializer.Serialize(new { query = "quarterly" }), cancel.Token));
        Assert.Equal(5, opened);
        Assert.NotNull(service.SetReadsPaused(office, revision, paused: true));
        stop = false;
        string unavailable = await tools.CallAsync(DesktopIntegrationTools.ReadToolName, JsonSerializer.Serialize(new { location = rich }), default);
        Assert.DoesNotContain("Synthetic quarterly notes", unavailable);
        Assert.Equal(5, opened);
    }

    [Theory]
    [InlineData(@"C:\Approved", @"C:\Approved\Quarterly Reports\Résumé.PDF", true)]
    [InlineData(@"C:\Approved", @"c:\approved\Report.rtf", false)]
    [InlineData(@"C:\Approved", @"C:\ApprovedElsewhere\Report.pdf", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\..\Report.pdf", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\NUL.rtf", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\Report.pdf:alternate", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\Report.rtf ", false)]
    [InlineData(@"\\server\share", @"\\server\share\Report.rtf", false)]
    [InlineData(@"C:\Approved", @"C:\Approved\Report.docm", false)]
    public void Held_office_admission_is_an_ordinary_exact_descendant_not_a_prefix_or_alias(
        string root, string path, bool expected) =>
        Assert.Equal(expected, LocalDepthPackStorage.IsExactOfficeTextDocumentPath(root, path));

    [Theory]
    [InlineData(true, true, false, 1, true)]
    [InlineData(false, true, false, 0, false)]
    [InlineData(true, false, false, 1, false)]
    [InlineData(true, true, true, 1, false)]
    public void The_same_held_leaf_needs_positive_link_custody_before_and_after_read(
        bool initialOrdinaryLink, bool finalOrdinaryLink, bool changedFileStamp, int expectedReads, bool publish)
    {
        using var buffer = new MemoryStream(new byte[] { 1, 2, 3 });
        long stamp = _stamp.UtcDateTime.ToFileTimeUtc();
        var original = new LocalDepthPackStorage.HeldOfficeFileState(stamp, stamp, stamp, 0);
        int checks = 0, reads = 0;
        var result = LocalDepthPackStorage.ReadHeldOfficeTextStream(buffer, 3, default,
            () => ++checks == 1 ? initialOrdinaryLink ? original : null
                : finalOrdinaryLink ? changedFileStamp ? original with { ChangeTime = stamp + 1 } : original : null,
            (held, written) =>
            {
                reads++;
                Assert.Same(buffer, held);
                Assert.Equal(_stamp, written);
                return "synthetic result";
            });
        Assert.Equal(expectedReads, reads);
        Assert.Equal(publish ? "synthetic result" : null, result);
        Assert.Equal(initialOrdinaryLink ? 2 : 1, checks);
    }

    [Theory]
    [InlineData(FileAttributes.Directory, true, true)]
    [InlineData(FileAttributes.Normal, false, true)]
    [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint, true, false)]
    [InlineData(FileAttributes.ReparsePoint, false, false)]
    [InlineData(FileAttributes.Offline, false, false)]
    [InlineData((FileAttributes)0x00400000, false, false)]
    [InlineData(FileAttributes.Directory, false, false)]
    [InlineData(FileAttributes.Normal, true, false)]
    public void Enumeration_selects_only_ordinary_attributes_of_the_expected_type(
        FileAttributes flags, bool directory, bool expected) =>
        Assert.Equal(expected, LocalDepthPackStorage.IsOrdinaryOfficeEnumerationEntry(flags, directory));

    [Fact]
    public void A_redirected_file_or_directory_never_reaches_the_new_held_format_reader()
    {
        // Linux allows disposable alias construction without workstation privileges.
        // On Windows the portable attribute checks above exercise the same rejection policy.
        if (!OperatingSystem.IsLinux()) return;
        string folder = _root.CreateSubdirectory("reviewed").FullName;
        string unrelated = _root.CreateSubdirectory("unrelated").FullName;
        string real = Path.Combine(folder, "Ordinary.rtf");
        string outside = Path.Combine(unrelated, "Unrelated.rtf");
        File.WriteAllText(real, "{\\rtf1 Ordinary report}");
        File.WriteAllText(outside, "{\\rtf1 Unrelated outside report}");
        _ = Directory.CreateSymbolicLink(Path.Combine(folder, "Redirected"), unrelated);
        _ = File.CreateSymbolicLink(Path.Combine(folder, "Alias.rtf"), outside);
        int calls = 0;
        var hits = OfficeDocumentReader.Read("office-documents", folder, DesktopReadLimits.Default,
            heldRead: (root, path, limit, ct, project) =>
            {
                calls++;
                Assert.Equal(real, path);
                return HoldSynthetic(root, path, limit, ct, project);
            });
        Assert.Equal("Ordinary report", Assert.Single(hits).Body);
        Assert.Equal(1, calls);
    }

    private DesktopItem? HoldSynthetic(string root, string path, int maximumBytes, CancellationToken ct,
        Func<Stream, DateTimeOffset, DesktopItem?> projection)
    {
        ct.ThrowIfCancellationRequested();
        Assert.StartsWith(root + Path.DirectorySeparatorChar, path, StringComparison.Ordinal);
        using var held = File.OpenRead(path);
        long time = _stamp.UtcDateTime.ToFileTimeUtc();
        var item = LocalDepthPackStorage.ReadHeldOfficeTextStream(held, maximumBytes, ct,
            () => new(time, time, time, 0), projection);
        Assert.True(held.CanRead); // PdfPig must not release the connector's retained file.
        return item;
    }

    private static void WritePdf(string path, IReadOnlyList<string> text)
    {
        using var file = File.Create(path);
        void Put(string value) => file.Write(Encoding.ASCII.GetBytes(value));
        Put("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        void Object(string value)
        {
            int number = offsets.Count;
            offsets.Add(file.Position);
            Put($"{number} 0 obj\n{value}\nendobj\n");
        }

        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object($"<< /Type /Pages /Count {text.Count} /Kids [{string.Join(' ', Enumerable.Range(0, text.Count).Select(i => $"{4 + i * 2} 0 R"))}] >>");
        Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        foreach (string line in text)
        {
            Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Resources << /Font << /F1 3 0 R >> >> /Contents {offsets.Count + 1} 0 R >>");
            string content = $"BT /F1 12 Tf 25 250 Td ({line}) Tj ET\n";
            Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        }
        long xref = file.Position;
        Put($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        foreach (long offset in offsets.Skip(1)) Put($"{offset:0000000000} 00000 n \n");
        Put($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    }

    public void Dispose() => _root.Delete(recursive: true);
}
