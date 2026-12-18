using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Draw = DocumentFormat.OpenXml.Drawing;
using Ppt = DocumentFormat.OpenXml.Presentation;

namespace PaRuX.Documents;

/// <summary>Structural text ownership for managed SDK presentations, not PowerPoint rendering.
/// Compiled from the same source by App and Server without sharing their application dependencies.</summary>
internal static class PresentationSdkText
{
    private const int MaxGroupDepth = 64;
    private const string TableUri = "http://schemas.openxmlformats.org/drawingml/2006/table";
    private const string StrictTableUri = "http://purl.oclc.org/ooxml/drawingml/table";

    internal static bool IsSlideVisible(Ppt.Slide slide)
    {
        foreach (var attribute in slide.GetAttributes())
            if (string.IsNullOrEmpty(attribute.NamespaceUri) && attribute.LocalName == "show")
                return attribute.Value?.Trim() is "1" or "true";
        return true;
    }

    internal static string ExtractWithoutNotes(string path, int maxLength, CancellationToken ct)
    {
        using PresentationDocument document = PresentationDocument.Open(path, false);
        IReadOnlyList<SlidePart> live = ResolveLiveSlides(document.PresentationPart, ct);

        var builder = new StringBuilder();
        for (int position = 0; position < live.Count; position++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = live[position].Slide ?? throw new InvalidDataException("This presentation has an unreadable slide.");
            if (!IsSlideVisible(slide)) continue;
            string heading = "[Slide " + (position + 1) + "]";
            if (heading.Length + Environment.NewLine.Length > maxLength - builder.Length) break;
            builder.AppendLine(heading);
            bool truncated = false, unverifiedDrawing = false;
            WriteOwnedDrawingText(slide, builder, maxLength,
                ref truncated, ref unverifiedDrawing, ct);
            if (builder.Length >= maxLength || truncated) break;
        }
        return builder.ToString();
    }

    internal static IReadOnlyList<SlidePart> ResolveLiveSlides(PresentationPart? presentationPart, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var deck = presentationPart;
        var presentation = deck?.Presentation;
        if (deck == null || presentation == null) throw new InvalidDataException("This presentation has no slide manifest.");
        var lists = presentation.Elements<Ppt.SlideIdList>().Take(2).ToArray();
        if (lists.Length == 0) return Array.Empty<SlidePart>();
        if (lists.Length != 1) throw new InvalidDataException("This presentation has more than one slide list.");

        // Resolve the complete ordered live list before reading any slide text. A slide
        // relationship that is not listed here is not a current slide. Do not read notes here.
        var live = new List<SlidePart>();
        var seen = new HashSet<Uri>();
        var ids = new HashSet<uint>();
        foreach (var item in lists[0].Elements<Ppt.SlideId>())
        {
            ct.ThrowIfCancellationRequested();
            string? id = item.RelationshipId?.Value;
            if (string.IsNullOrWhiteSpace(id) || item.Id?.Value is not uint slideId || !ids.Add(slideId) ||
                !deck.TryGetPartById(id, out var linked) || linked is not SlidePart part || !seen.Add(part.Uri))
                throw new InvalidDataException("This presentation has an unresolved or repeated slide.");
            live.Add(part);
        }

        return live;
    }

    // Same structural owner rules as archived slide text, over the already-open SDK tree.
    // Do not traverse fallback/extension/relationship objects, templates, or unknown shapes.
    internal static void WriteOwnedDrawingText(Ppt.Slide slide, StringBuilder output, int maxLength,
        ref bool truncated, ref bool unverifiedDrawing, CancellationToken ct)
    {
        WriteOwnedDrawingTextFromPage(slide, output, maxLength, ref truncated, ref unverifiedDrawing, ct);
    }

    internal static void WriteOwnedNotesText(Ppt.NotesSlide notes, StringBuilder output, int maxLength,
        ref bool truncated, ref bool unverifiedDrawing, CancellationToken ct)
    {
        WriteOwnedDrawingTextFromPage(notes, output, maxLength, ref truncated, ref unverifiedDrawing, ct);
    }

    private static void WriteOwnedDrawingTextFromPage(OpenXmlElement page, StringBuilder output, int maxLength,
        ref bool truncated, ref bool unverifiedDrawing, CancellationToken ct)
    {
        Ppt.CommonSlideData? common = OnlyChild<Ppt.CommonSlideData>(page);
        Ppt.ShapeTree? tree = common == null ? null : OnlyChild<Ppt.ShapeTree>(common);
        if (tree != null)
            ReadDrawingGroup(tree, output, maxLength, 0, ref truncated, ref unverifiedDrawing, ct);
    }

    private static void ReadDrawingGroup(OpenXmlElement group, StringBuilder output, int maxLength, int depth,
        ref bool truncated, ref bool unverifiedDrawing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsVisible<Ppt.NonVisualGroupShapeProperties>(group)) return;
        if (depth > MaxGroupDepth) { truncated = true; return; }
        foreach (var owner in group.ChildElements)
        {
            ct.ThrowIfCancellationRequested();
            if (output.Length >= maxLength) { truncated = true; return; }
            switch (owner)
            {
                case Ppt.GroupShape children:
                    ReadDrawingGroup(children, output, maxLength, depth + 1, ref truncated, ref unverifiedDrawing, ct);
                    break;
                case Ppt.Shape shape when IsVisible<Ppt.NonVisualShapeProperties>(shape):
                    ReadTextBody(OnlyChild<Ppt.TextBody>(shape), output, maxLength, ref truncated, ct);
                    break;
                case Ppt.GraphicFrame frame when IsVisible<Ppt.NonVisualGraphicFrameProperties>(frame):
                    if (!ReadInlineTable(frame, output, maxLength, ref truncated, ct)) unverifiedDrawing = true;
                    break;
                case AlternateContent or OpenXmlUnknownElement or Ppt.ConnectionShape:
                    unverifiedDrawing = true;
                    break;
            }
        }
    }

    private static T? OnlyChild<T>(OpenXmlElement owner) where T : OpenXmlElement
    {
        using IEnumerator<T> matches = owner.Elements<T>().GetEnumerator();
        if (!matches.MoveNext()) return null;
        T first = matches.Current;
        return matches.MoveNext() ? null : first;
    }

    private static bool IsVisible<T>(OpenXmlElement owner) where T : OpenXmlElement
    {
        T? nonvisual = OnlyChild<T>(owner);
        Ppt.NonVisualDrawingProperties? descriptor = nonvisual == null ? null : OnlyChild<Ppt.NonVisualDrawingProperties>(nonvisual);
        return descriptor != null && (descriptor.Hidden?.InnerText?.Trim() is null or "0" or "false");
    }

    private static bool ReadInlineTable(Ppt.GraphicFrame frame, StringBuilder output, int maxLength, ref bool truncated, CancellationToken ct)
    {
        Draw.Graphic? graphic = OnlyChild<Draw.Graphic>(frame);
        Draw.GraphicData? data = graphic == null ? null : OnlyChild<Draw.GraphicData>(graphic);
        if (data == null || data.Uri?.Value is not (TableUri or StrictTableUri)) return false;
        Draw.Table? table = OnlyChild<Draw.Table>(data);
        if (table == null) return false;
        foreach (Draw.TableRow row in table.Elements<Draw.TableRow>())
        foreach (Draw.TableCell cell in row.Elements<Draw.TableCell>())
        {
            ct.ThrowIfCancellationRequested();
            if (cell.HorizontalMerge?.InnerText?.Trim() is not (null or "0" or "false") ||
                cell.VerticalMerge?.InnerText?.Trim() is not (null or "0" or "false"))
                continue;
            ReadTextBody(OnlyChild<Draw.TextBody>(cell), output, maxLength, ref truncated, ct);
            if (output.Length >= maxLength) { truncated = true; return true; }
        }
        return true;
    }

    private static void ReadTextBody(OpenXmlElement? body, StringBuilder output, int maxLength, ref bool truncated, CancellationToken ct)
    {
        if (body == null) return;
        foreach (Draw.Paragraph paragraph in body.Elements<Draw.Paragraph>())
        {
            ct.ThrowIfCancellationRequested();
            int paragraphStart = output.Length;
            foreach (OpenXmlElement item in paragraph.ChildElements)
            {
                ct.ThrowIfCancellationRequested();
                string? text = item switch
                {
                    Draw.Break => Environment.NewLine,
                    Draw.Run or Draw.Field => OnlyChild<Draw.Text>(item)?.Text,
                    _ => null
                };
                if (string.IsNullOrEmpty(text)) continue;
                // No separator is implicit between formatting runs. Reserve one
                // paragraph terminator before each append and never copy a run
                // that would exceed the caller's cap.
                if ((long)text.Length + Environment.NewLine.Length > maxLength - output.Length)
                {
                    output.Length = paragraphStart;
                    truncated = true;
                    return;
                }
                output.Append(text);
            }
            if (output.Length != paragraphStart) output.AppendLine();
        }
    }
}
