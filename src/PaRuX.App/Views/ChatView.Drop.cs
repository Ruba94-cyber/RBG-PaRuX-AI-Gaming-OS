using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;

namespace PaRuX.Views
{
    /// <summary>
    /// Drop files on the chat (or paste files from Explorer with Ctrl+V, the keyboard path; the Attach buttons remain the other one).
    /// What is accepted is decided by <see cref="AttachmentDropPolicy"/> with the same limits as the Attach button; every refusal is said
    /// in plain words and accepted files show up as the usual attachment chips (name, size, remove button) before anything is sent.
    /// </summary>
    public sealed partial class ChatView
    {
        private void InitFileDrop()
        {
            AllowDrop = true;
            // handledEventsToo: the composer TextBox marks its own drag events handled for text.
            AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnChatFileDragOver), true);
            AddHandler(UIElement.DropEvent, new DragEventHandler(OnChatFileDrop), true);
            InputBox.Paste += OnComposerPaste;
        }

        private DropLimits CurrentDropLimits()
        {
            AppSettings s = SettingsStore.Current.Data;
            return new DropLimits(
                Math.Max(1, s.MaxImagesPerMessage), 1, 1, Math.Max(1, s.MaxDocumentsPerMessage),
                Math.Max(1, s.MaxImageMegabytes) * 1024L * 1024L, Math.Max(1, s.MaxVideoMegabytes) * 1024L * 1024L,
                ChatAudioAttachmentPolicy.MaxBytes, Math.Max(1, s.MaxDocumentMegabytes) * 1024L * 1024L);
        }

        private DropCounts CurrentDropCounts()
        {
            int images = _pendingAttachments.Count(a => a.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true);
            int videos = _pendingAttachments.Count(a => a.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true);
            int audio = _pendingAttachments.Count(a => ChatAudioAttachmentPolicy.IsAudioMediaType(a.MediaType));
            return new DropCounts(images, videos, audio, _pendingAttachments.Count - images - videos - audio);
        }

        private async void OnChatFileDragOver(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            DragOperationDeferral deferral = e.GetDeferral();
            try
            {
                Conversation owner = ChatSession.Current.Conversation;
                ComposerAttachmentVisit? visit = _boundAttachmentVisit;
                if (!CanAttachToComposer(owner, visit))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }
                e.AcceptedOperation = DataPackageOperation.Copy;
                IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
                if (!CanAttachToComposer(owner, visit))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }
                DropPlan plan = await PlanAsync(items, CurrentDropCounts(), CurrentDropLimits());
                if (!CanAttachToComposer(owner, visit))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }
                e.DragUIOverride.Caption = ChatSession.Current.IsBusy
                    ? T("Wait for the reply to finish", "Attendi la fine della risposta")
                    : plan.DragCaption(UiText.IsItalian);
                e.DragUIOverride.IsGlyphVisible = false;
                if (plan.Accepted.Count == 0) e.AcceptedOperation = DataPackageOperation.None;
            }
            catch (Exception ex) { Log.Write("Chat drag-over failed: " + ex.Message); }
            finally { deferral.Complete(); }
        }

        private async void OnChatFileDrop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            DragOperationDeferral deferral = e.GetDeferral();
            Conversation owner = ChatSession.Current.Conversation;
            ComposerAttachmentVisit? visit = _boundAttachmentVisit;
            try
            {
                if (!CanAttachToComposer(owner, visit))
                {
                    ShowTransientStatus(T("Wait for the reply to finish before attaching files.", "Attendi la fine della risposta prima di allegare file."));
                    return;
                }
                await AttachStorageItemsAsync(owner, visit, await e.DataView.GetStorageItemsAsync());
            }
            catch (Exception ex)
            {
                Log.Write("Chat drop failed: " + ex);
                if (OwnsComposerVisit(owner, visit))
                    ShowTransientStatus(T("Couldn't attach the dropped items: ", "Impossibile allegare gli elementi trascinati: ") + ex.Message);
            }
            finally { deferral.Complete(); }
        }

        private async void OnComposerPaste(object sender, TextControlPasteEventArgs e)
        {
            try
            {
                DataPackageView view = Clipboard.GetContent();
                if (!view.Contains(StandardDataFormats.StorageItems)) return;   // plain text paste: untouched
                e.Handled = true;
                Conversation owner = ChatSession.Current.Conversation;
                ComposerAttachmentVisit? visit = _boundAttachmentVisit;
                if (!CanAttachToComposer(owner, visit)) return;
                await AttachStorageItemsAsync(owner, visit, await view.GetStorageItemsAsync());
            }
            catch (Exception ex) { Log.Write("Composer paste of files failed: " + ex.Message); }
        }

        private static async Task<DropPlan> PlanAsync(IReadOnlyList<IStorageItem> items, DropCounts? counts, DropLimits? limits)
        {
            var dropped = new List<DroppedItem>();
            foreach (IStorageItem item in items)
            {
                if (item is StorageFile file)
                {
                    long size = 0;
                    try { size = (long)(await file.GetBasicPropertiesAsync()).Size; } catch (Exception) { }
                    bool link = false;
                    try { link = (File.GetAttributes(file.Path) & System.IO.FileAttributes.ReparsePoint) != 0; } catch (Exception) { }
                    dropped.Add(new DroppedItem(file.Name, false, size, link));
                }
                else dropped.Add(new DroppedItem(item.Name, true, 0));
            }
            return AttachmentDropPolicy.Plan(dropped, DropTarget.Chat, counts, limits);
        }

        /// <summary>Applies the policy, copies each accepted file into PaRuX's attachments folder and adds the chip.</summary>
        private async Task AttachStorageItemsAsync(Conversation owner,
            ComposerAttachmentVisit? visit, IReadOnlyList<IStorageItem> items)
        {
            if (!CanAttachToComposer(owner, visit)) return;
            DropPlan plan = await PlanAsync(items, CurrentDropCounts(), CurrentDropLimits());
            if (!CanAttachToComposer(owner, visit)) return;
            StorageFolder destination = await StorageFolder.GetFolderFromPathAsync(AppPaths.AttachmentsDir);
            int attached = 0;
            var failed = new List<string>();
            for (int i = 0; i < items.Count && i < plan.Decisions.Count; i++)
            {
                if (!CanAttachToComposer(owner, visit)) return;
                DropDecision decision = plan.Decisions[i];
                if (!decision.Accepted || items[i] is not StorageFile file) continue;
                try
                {
                    StorageQuotaService.EnsureCapacity(decision.Item.SizeBytes);
                    string ext = Path.GetExtension(file.Name).ToLowerInvariant();
                    if (!CanAttachToComposer(owner, visit)) return;
                    var attachment = new ChatAttachment
                    {
                        FileName = file.Name,
                        MediaType = decision.Kind == DroppedKind.Audio ? ChatAudioAttachmentPolicy.MediaTypeFor(ext)! : MediaTypeFor(ext),
                        SizeBytes = decision.Item.SizeBytes
                    };
                    if (!await CopyToExactComposerAsync(owner, visit, destination, ext, attachment,
                        (stage, name) => CopyIntoAttachmentsAsync(file, stage, name))) return;
                    attached++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed.Add(file.Name + ": " + ex.Message);
                }
            }
            if (!OwnsComposerVisit(owner, visit)) return;
            if (attached > 0) { RefreshAttachmentPanel(); UpdateRouteLabel(); InputBox.Focus(FocusState.Programmatic); }

            // Honest result: what was attached, what was refused and why, what failed to copy.
            string summary = AttachedSummary(attached, plan, failed);
            if (!string.IsNullOrWhiteSpace(summary)) ShowTransientStatus(summary);
        }

        /// <summary>Only a pending chip in the exact current composer may adopt this copy.</summary>
        private async Task<bool> CopyToExactComposerAsync(Conversation owner, ComposerAttachmentVisit? visit,
            StorageFolder destination, string extension, ChatAttachment attachment, Func<StorageFolder, string, Task<string>> copy)
        {
            if (!CanAttachToComposer(owner, visit)) return false;
            if (extension.Length > 16 || extension.Any(c => c != '.' && !char.IsAsciiLetterOrDigit(c)))
                throw new IOException("The attachment extension is not supported.");

            string id = Guid.NewGuid().ToString("N");
            string root = Path.GetFullPath(destination.Path);
            string stageName = ".pending-chat-" + id;
            string stagePath = Path.Combine(root, stageName);
            const string payloadName = "attachment.part";
            string stagedFile = Path.Combine(stagePath, payloadName);
            string final = Path.Combine(root, id + extension);
            StorageFolder stage = await destination.CreateFolderAsync(stageName, CreationCollisionOption.FailIfExists);
            // Never clean up an unverified path supplied by a storage provider.
            if (!string.Equals(Path.GetFullPath(stage.Path), stagePath, StringComparison.Ordinal)
                || !IsOrdinaryAttachmentStage(stagePath)) throw new IOException("The local attachment staging folder is unavailable.");

            try
            {
                if (!CanAttachToComposer(owner, visit)) return false;
                string copiedPath = await copy(stage, payloadName);
                if (!CanAttachToComposer(owner, visit)) return false;
                if (!string.Equals(Path.GetFullPath(copiedPath), stagedFile, StringComparison.Ordinal)
                    || !IsOrdinaryAttachmentStage(stagePath)
                    || !IsOrdinaryAttachmentStage(stagedFile, directory: false)
                    || new FileInfo(stagedFile).Length != attachment.SizeBytes)
                    throw new IOException("The local attachment copy did not match the reviewed file size.");

                bool audio = ChatAudioAttachmentPolicy.IsAudioMediaType(attachment.MediaType);
                TimeSpan? duration = null;
                if (audio && extension == ".wav")
                {
                    try
                    {
                        using var fs = new FileStream(stagedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                        duration = ChatAudioAttachmentPolicy.TryReadWavDuration(fs);
                    }
                    catch (IOException) { }
                }

                // Preserve the existing filename/format in the final store. Do not
                // yield between this last visit check, no-replace move, and adoption.
                if (!CanAttachToComposer(owner, visit)) return false;
                File.Move(stagedFile, final, overwrite: false);
                attachment.LocalPath = final;
                _pendingAttachments.Add(attachment);
                if (audio) _audioDurations[attachment.Id] = duration;
                return true;
            }
            finally
            {
                try
                {
                    if (IsOrdinaryAttachmentStage(stagePath))
                    {
                        // Only the specifically named leaf in this exclusively
                        // created stage; never recursive, never a published copy.
                        if (File.Exists(stagedFile) && IsOrdinaryAttachmentStage(stagedFile, directory: false))
                            File.Delete(stagedFile);
                        Directory.Delete(stagePath, recursive: false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private static bool IsOrdinaryAttachmentStage(string path, bool directory = true)
        {
            const FileAttributes recall = (FileAttributes)0x00440000;
            FileAttributes attributes = File.GetAttributes(path);
            return attributes.HasFlag(FileAttributes.Directory) == directory
                && (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline | recall)) == 0;
        }

        /// <summary>
        /// Copies one dropped/pasted file into the attachments folder. A file dragged from Explorer into this unpackaged app
        /// is a brokered StorageFile whose CopyAsync fails with InvalidOperationException ("not valid due to the current
        /// state of the object"), so a file with a real local path is copied with System.IO (never moved, never overwritten);
        /// only items without a path (virtual/shell items) still use CopyAsync.
        /// </summary>
        private static async Task<string> CopyIntoAttachmentsAsync(StorageFile file, StorageFolder destination, string storedName)
        {
            string target = Path.Combine(destination.Path, storedName);
            if (!string.IsNullOrWhiteSpace(file.Path) && File.Exists(file.Path))
            {
                await Task.Run(() => File.Copy(file.Path, target, overwrite: false)).ConfigureAwait(true);
                return target;
            }
            StorageFile stored = await file.CopyAsync(destination, storedName, NameCollisionOption.FailIfExists);
            return stored.Path;
        }

        private static string AttachedSummary(int attached, DropPlan plan, IReadOnlyList<string> failed)
        {
            var parts = new List<string>();
            if (attached > 0) parts.Add(UiText.Pick(attached + " attachment(s) ready to send.", attached + " allegato/i pronto/i da inviare."));
            foreach (DropDecision d in plan.Rejected.Take(3))
                parts.Add(d.Item.Name + ": " + UiText.Pick(d.ReasonEn, d.ReasonIt));
            if (plan.Rejected.Count > 3)
                parts.Add(UiText.Pick("and " + (plan.Rejected.Count - 3) + " more not attached.", "e altri " + (plan.Rejected.Count - 3) + " non allegati."));
            foreach (string f in failed.Take(2)) parts.Add(UiText.Pick("Copy failed: ", "Copia non riuscita: ") + f);
            return string.Join(" ", parts);
        }
    }
}
