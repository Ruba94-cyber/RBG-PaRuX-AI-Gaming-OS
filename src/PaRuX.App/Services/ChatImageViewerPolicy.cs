using System;
using System.Collections.Generic;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatImageViewerPolicy
{
    internal static int FindInitial<T>(IReadOnlyList<T> images, T requested,
        Func<T, string?> identity, Func<T, string?> path)
    {
        string? expectedId = identity(requested);
        string? expectedPath = path(requested);
        if (string.IsNullOrEmpty(expectedId) || string.IsNullOrEmpty(expectedPath)) return -1;
        int found = -1;
        for (int i = 0; i < images.Count; i++)
        {
            T candidate = images[i];
            if (!string.Equals(identity(candidate), expectedId, StringComparison.Ordinal)
                || !string.Equals(path(candidate), expectedPath, StringComparison.Ordinal)) continue;
            if (found != -1) return -1;
            found = i;
        }
        return found;
    }

    internal static T? NavigationFocusTarget<T>(T? activated, T? keyboardFocused, T previous, T next, T fit,
        bool previousEnabled, bool nextEnabled) where T : class
    {
        if (activated is null || !ReferenceEquals(keyboardFocused, activated)) return null;
        if (ReferenceEquals(activated, previous) && !previousEnabled) return nextEnabled ? next : fit;
        if (ReferenceEquals(activated, next) && !nextEnabled) return previousEnabled ? previous : fit;
        return null;
    }

    // Metadata and ownership as observed when the frame was selected.
    // This is not a byte hash of the on-disk file.
    internal sealed class FileSelection(Conversation owner, ChatAttachment image)
    {
        private readonly string _id = image.Id;
        private readonly string _path = image.LocalPath;
        private readonly string _name = image.FileName;
        private readonly string _type = image.MediaType;
        private readonly long _size = image.SizeBytes;
        private readonly string? _job = image.MediaJobId;

        internal ChatAttachment Image => image;

        internal bool IsOwnedBy(Conversation current)
        {
            if (!ReferenceEquals(current, owner) || string.IsNullOrEmpty(_id) || string.IsNullOrEmpty(_path)
                || image.Id != _id || image.LocalPath != _path || image.FileName != _name || image.MediaType != _type
                || image.SizeBytes != _size || image.MediaJobId != _job)
                return false;
            bool found = false;
            foreach (var message in owner.Messages)
            {
                if (message.Attachments is null) continue;
                foreach (var attachment in message.Attachments)
                {
                    if (attachment.Id != _id || attachment.LocalPath != _path) continue;
                    if (found || !ReferenceEquals(attachment, image)) return false;
                    found = true;
                }
            }
            return found;
        }
    }

    internal static (int NavigationColumns, int FileColumns, double PanelHeight, double ViewportHeight)
        Measure(double windowWidth, double windowHeight)
    {
        bool compact = !double.IsFinite(windowWidth) || windowWidth < 560;
        double height = double.IsFinite(windowHeight) ? windowHeight : 420;
        double panel = Math.Clamp(height - 110, 160, 680);
        return (compact ? 2 : 4, compact ? 2 : 3, panel, Math.Clamp(panel - 170, 100, 520));
    }
}
