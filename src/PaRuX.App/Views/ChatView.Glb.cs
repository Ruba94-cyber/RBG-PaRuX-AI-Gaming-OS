using System;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using GlbPreviewPart = PaRuX.Server.GlbPreviewPart;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private sealed record GlbEditDraft(double Yaw, double Pitch, double Roll, double Scale,
        double XScale, double YScale, double ZScale, bool AxesInitialized, bool Separate,
        bool TargetMode, string Target, int TargetAxisIndex, bool ExactAxisMode, string ExactAxisSizes,
        bool Ground, bool KeepGroundXZ, bool BoundsPivot, bool CenterXZ,
        string XOffset, string YOffset, string ZOffset);

    private async void PreviewLocalGlb_Click(object sender, RoutedEventArgs args) =>
        await OpenLocalGlbAsync();

    private Task PreviewSavedLocalGlbAsync(ChatAttachment attachment) => OpenLocalGlbAsync(attachment);

    private async Task OpenLocalGlbAsync(ChatAttachment? sourceCard = null)
    {
        if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root || GamingManager.Current.IsActive) return;
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        if (owner.IsIncognito) return;
        string? selectedPath = sourceCard?.LocalPath;
        var gaming = GamingManager.Current;
        var dispatcher = DispatcherQueue;
        using var lifetime = new CancellationTokenSource();
        CancellationToken ct = lifetime.Token;
        ContentDialog? showing = null;
        bool StillHere() => IsLoaded && Visibility == Visibility.Visible && !owner.IsIncognito && !ct.IsCancellationRequested && ReferenceEquals(XamlRoot, root) && !gaming.IsActive
            && ReferenceEquals(owner, session.Conversation)
            && (sourceCard == null || session.CanEditChatMedia(owner, sourceCard, selectedPath));
        void Invalidate()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { return; }
            dispatcher.TryEnqueue(() =>
            {
                try { showing?.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }
        void OnUnloaded(object sender, RoutedEventArgs args) => Invalidate();
        void OnGamingChanged(object? sender, EventArgs args)
        {
            if (gaming.IsActive) Invalidate();
        }

        // Register before the picker or any background work. Returning to the original chat
        // or reloading this view cannot renew an invalidated operation.
        session.ConversationChanged += Invalidate;
        Unloaded += OnUnloaded;
        gaming.StateChanged += OnGamingChanged;
        long visibilityCallback = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            // Moving to another workspace hides the cached Chat without unloading it.
            if (Visibility != Visibility.Visible) Invalidate();
        });
        try
        {
            if (!StillHere()) return;
            string path;
            if (sourceCard == null)
            {
                if (App.MainWin is not { } window) return;
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add(".glb");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
                Windows.Storage.StorageFile? selected = await picker.PickSingleFileAsync();
                if (selected == null || !StillHere()) return;
                path = selected.Path;
            }
            else
            {
                if (selectedPath == null) return;
                path = Path.GetFullPath(selectedPath);
                string expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.GeneratedModelsDir));
                if (!string.Equals(Path.GetDirectoryName(path), expected, StringComparison.OrdinalIgnoreCase)) return;
            }
            await PreviewAndOrientGlbAsync(session, owner, root, path, StillHere, dialog => showing = dialog, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (GlbError(ex))
        {
            if (StillHere()) ShowGlbError();
        }
        finally
        {
            showing = null;
            UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);
            gaming.StateChanged -= OnGamingChanged;
            Unloaded -= OnUnloaded;
            session.ConversationChanged -= Invalidate;
        }
    }

    private async Task PreviewAndOrientGlbAsync(ChatSession session, Conversation owner, XamlRoot root, string path,
        Func<bool> StillHere, Action<ContentDialog?> setShowing, CancellationToken ct)
    {
        if (!StillHere()) return;
        (byte[] source, PrintableStlViewport original, LocalGlbPreview.InspectedPart[] parts, byte[] originalDigest) = await Task.Run(() =>
        {
            byte[] bytes = ReadLocalGlb(path, ct);
            var (view, projectedParts) = LocalGlbPreview.ReadWithParts(bytes, ct);
            return (bytes, view, projectedParts, ComputeGlbDigest(bytes, ct));
        }, ct);
        if (!StillHere()) return;

        var viewportHolder = new StackPanel();
        var originalPreview = LocalGlbPreviewPanel.CreateInteractive(original, T, "Chat_GLB_Local", ownsPreview: StillHere);
        var originalPanel = originalPreview.Panel;
        var activePreview = originalPreview;
        viewportHolder.Children.Add(originalPanel);
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(viewportHolder);
        ComboBox? partChoice = null;
        if (parts.Length != 0)
        {
            partChoice = new ComboBox { Header = T("Inspect an original part (read only)", "Esamina una parte originale (sola lettura)") };
            AutomationProperties.SetAutomationId(partChoice, "Chat_GLB_OriginalPart");
            for (int i = 0; i < parts.Length; i++)
                partChoice.Items.Add(T($"Part {i + 1}", $"Parte {i + 1}"));
            var partInfo = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(partInfo, "Chat_GLB_OriginalPart_Dimensions");
            partChoice.SelectionChanged += (_, _) =>
            {
                if (!StillHere()) return;
                if ((uint)partChoice.SelectedIndex >= (uint)parts.Length)
                {
                    partInfo.Text = string.Empty;
                    return;
                }
                var inspected = parts[partChoice.SelectedIndex];
                var part = inspected.Descriptor;
                int uses = 0;
                if (part.MaterialIndex is int material)
                    foreach (var row in parts)
                        if (row.Descriptor.MaterialIndex == material) uses++;
                string node = part.NodeIndex is int n ? T($"Node index: {n}. ", $"Indice nodo: {n}. ") : "";
                string materialInfo = part.MaterialIndex is int m
                    ? T($"Material index: {m} ({uses} parts in the original preview).",
                        $"Indice materiale: {m} ({uses} parti nell’anteprima dell’originale).")
                    : T("No explicit material.", "Nessun materiale esplicito.");
                partInfo.Text = node + T($"Mesh index: {part.MeshIndex}. Primitive index: {part.PrimitiveIndex}. Triangles: {part.TriangleCount}. ",
                    $"Indice mesh: {part.MeshIndex}. Indice primitiva: {part.PrimitiveIndex}. Triangoli: {part.TriangleCount}. ") + materialInfo;
                var (x, y, z) = inspected.SizeMillimetres;
                partInfo.Text += "\n" + T("Original part size (X × Y × Z): ", "Ingombro parte originale (X × Y × Z): ")
                    + $"{x:G6} × {y:G6} × {z:G6} mm";
                var min = inspected.MinMetres;
                var max = inspected.MaxMetres;
                partInfo.Text += "\n" + T("Scene bounds (X, Y, Z in metres): ", "Limiti nella scena (X, Y, Z in metri): ")
                    + $"({min.X:G9}; {min.Y:G9}; {min.Z:G9}) → ({max.X:G9}; {max.Y:G9}; {max.Z:G9})";
            };
            content.Children.Add(partChoice);
            content.Children.Add(partInfo);
        }
        bool editAvailable = source.Length <= LocalGlbOrientation.MaximumSourceBytes && session.CanSaveGlbCopy(owner);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T("Inspect GLB", "Esamina GLB"),
            Content = new ScrollViewer { Content = content, MaxHeight = 520 },
            PrimaryButtonText = editAvailable ? T("Save reviewed copy", "Salva copia verificata") : "",
            IsPrimaryButtonEnabled = false, CloseButtonText = T("Done", "Fine"),
            DefaultButton = ContentDialogButton.Close
        };
        byte[]? revised = null;
        Func<bool>? matchesReview = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (revised == null || !StillHere() || !session.CanSaveGlbCopy(owner) || matchesReview?.Invoke() != true)
                args.Cancel = true;
        };
        using var editLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var editToken = editLifetime.Token;
        bool closed = false, busy = false;
        if (partChoice is { } selector)
        {
            var isolate = new Button { Content = T("Preview only this part", "Mostra solo questa parte"), IsEnabled = false };
            AutomationProperties.SetAutomationId(isolate, "Chat_GLB_OriginalPart_Isolate");
            var closePart = new Button { Content = T("Hide isolated preview", "Nascondi anteprima isolata"), IsEnabled = false };
            AutomationProperties.SetAutomationId(closePart, "Chat_GLB_OriginalPart_HideIsolated");
            var partStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(partStatus, AutomationLiveSetting.Polite);
            var isolatedHolder = new StackPanel();
            int partControls = content.Children.IndexOf(selector) + 2;
            content.Children.Insert(partControls, isolate);
            content.Children.Insert(partControls + 1, closePart);
            content.Children.Insert(partControls + 2, partStatus);
            content.Children.Insert(partControls + 3, isolatedHolder);
            long selectionVersion = 0;
            bool pending = false;
            void HideIsolated()
            {
                selectionVersion++;
                isolatedHolder.Children.Clear();
                partStatus.Text = string.Empty;
                closePart.IsEnabled = false;
                isolate.IsEnabled = !closed && !pending && StillHere() && (uint)selector.SelectedIndex < (uint)parts.Length;
            }
            selector.SelectionChanged += (_, _) => HideIsolated();
            closePart.Click += (_, _) => HideIsolated();
            isolate.Click += async (_, _) =>
            {
                int index = selector.SelectedIndex;
                if (closed || pending || busy || !StillHere() || (uint)index >= (uint)parts.Length) return;
                HideIsolated();
                long requested = selectionVersion;
                pending = true;
                isolate.IsEnabled = false;
                closePart.IsEnabled = true;
                partStatus.Text = T("Preparing an isolated wireframe…", "Preparazione del reticolo isolato…");
                bool OwnsPart() => !closed && StillHere() && requested == selectionVersion && selector.SelectedIndex == index;
                try
                {
                    var selected = parts[index].Descriptor;
                    PrintableStlViewport view = await Task.Run(
                        () => LocalGlbPreview.ReadIsolatedPart(source, index, selected, editToken), editToken);
                    if (!OwnsPart()) return;
                    isolatedHolder.Children.Add(LocalGlbPreviewPanel.CreateInteractive(view, T, "Chat_GLB_IsolatedPart",
                        initialCamera: originalPreview.ReadCamera() with { Zoom = 1, Pan = default }, ownsPreview: OwnsPart).Panel);
                    partStatus.Text = T($"Part {index + 1} only: read-only geometry, framed separately. The original and any reviewed copy are unchanged.",
                        $"Solo la parte {index + 1}: geometria in sola lettura, con inquadratura separata. L’originale e l’eventuale copia verificata non cambiano.");
                }
                catch (OperationCanceledException) when (editToken.IsCancellationRequested) { }
                catch (Exception ex) when (GlbError(ex))
                {
                    if (OwnsPart())
                        partStatus.Text = T("This part could not be isolated. The original preview is still available.",
                            "Non è stato possibile isolare questa parte. L’anteprima originale è ancora disponibile.");
                }
                finally
                {
                    pending = false;
                    if (!closed && StillHere())
                        isolate.IsEnabled = (uint)selector.SelectedIndex < (uint)parts.Length;
                }
            };
        }
        if (editAvailable)
        {
            var colorChoice = new ComboBox { Header = T("New base color for the inspected part", "Nuovo colore base per la parte selezionata"),
                Visibility = Visibility.Collapsed };
            colorChoice.Items.Add(T("Red", "Rosso"));
            colorChoice.Items.Add(T("Green", "Verde"));
            colorChoice.Items.Add(T("Blue", "Blu"));
            AutomationProperties.SetAutomationId(colorChoice, "Chat_GLB_OriginalPart_NewColor");
            var colorReview = new Button { Content = T("Review color-only copy", "Verifica copia con solo il nuovo colore"),
                Visibility = Visibility.Collapsed, IsEnabled = false };
            var includeTransform = new CheckBox
            {
                Content = T("Include the current model transform", "Includi la trasformazione attuale del modello"),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(includeTransform, "Chat_GLB_OriginalPart_IncludeTransform");
            var colorHelp = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(colorReview, "Chat_GLB_OriginalPart_ReviewColor");
            if (partChoice is not null)
            {
                content.Children.Add(colorChoice);
                content.Children.Add(includeTransform);
                content.Children.Add(colorReview);
                content.Children.Add(colorHelp);
            }
            var yaw = new Slider { Header = T("Model yaw (degrees)", "Rotazione modello (gradi)"), Minimum = -180, Maximum = 180, StepFrequency = 1 };
            var pitch = new Slider { Header = T("Model rotation around X (degrees)", "Rotazione modello attorno a X (gradi)"),
                Minimum = -LocalGlbOrientation.MaximumAngleDegrees, Maximum = LocalGlbOrientation.MaximumAngleDegrees, StepFrequency = 1 };
            var halfTurnX = new Button { Content = T("Set X to 180°", "Imposta X a 180°") };
            AutomationProperties.SetAutomationId(halfTurnX, "Chat_GLB_Orientation_HalfTurnX");
            halfTurnX.Click += (_, _) => { if (!closed && !busy && StillHere() && session.CanSaveGlbCopy(owner)) pitch.Value = LocalGlbOrientation.MaximumAngleDegrees; };
            var roll = new Slider { Header = T("Model roll around Z (degrees)", "Rotazione modello attorno a Z (gradi)"), Minimum = -180, Maximum = 180, StepFrequency = 1 };
            var exactAngles = new TextBox
            {
                Header = T("Exact model angles: X; Y; Z", "Angoli esatti del modello: X; Y; Z"),
                PlaceholderText = "17; -43; 6", MaxLength = 32
            };
            AutomationProperties.SetAutomationId(exactAngles, "Chat_GLB_ExactAngles");
            AutomationProperties.SetHelpText(exactAngles, T(
                "Enter three whole degrees from -180 to 180, separated by semicolons. Use Apply exact angles to set the model sliders.",
                "Inserisci tre angoli interi da -180 a 180, separati da punti e virgola. Premi Applica angoli esatti per impostare i cursori del modello."));
            var applyAngles = new Button { Content = T("Apply exact angles", "Applica angoli esatti") };
            AutomationProperties.SetAutomationId(applyAngles, "Chat_GLB_ApplyExactAngles");
            var angleFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(angleFeedback, AutomationLiveSetting.Polite);
            var scale = new Slider { Minimum = LocalGlbOrientation.MinimumScalePercent, Maximum = LocalGlbOrientation.MaximumScalePercent,
                Value = 100, StepFrequency = 5, Header = T("Model scale from origin: 100%", "Scala del modello dall’origine: 100%") };
            AutomationProperties.SetAutomationId(scale, "Chat_GLB_ModelScale_Percent");
            var targetMode = new CheckBox
            {
                Content = T("Fit a dimension proportionally (mm)", "Adatta proporzionalmente una dimensione (mm)")
            };
            AutomationProperties.SetAutomationId(targetMode, "Chat_GLB_TargetSize_Enable");
            var targetAxis = new ComboBox
            {
                Header = T("Dimension after model rotation", "Dimensione dopo la rotazione del modello"),
                Visibility = Visibility.Collapsed
            };
            targetAxis.Items.Add(T("Longest (X, Y or Z)", "Maggiore (X, Y o Z)"));
            targetAxis.Items.Add("X");
            targetAxis.Items.Add("Y");
            targetAxis.Items.Add("Z");
            targetAxis.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(targetAxis, "Chat_GLB_TargetSize_Axis");
            var targetMm = new TextBox
            {
                Header = T("Target dimension (mm)", "Dimensione desiderata (mm)"),
                PlaceholderText = T("For example, 75 or 75.4", "Per esempio, 75 o 75,4"),
                MaxLength = 32, Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(targetMm, "Chat_GLB_TargetSize_Millimetres");
            AutomationProperties.SetHelpText(targetMm, T(
                "Enter 1 to 1000000 mm with at most one decimal using a dot or comma. Proportional resize is limited to 25%–400% and cannot be combined with separate axes. Ground placement can be applied after resizing.",
                "Inserisci da 1 a 1000000 mm con al massimo un decimale separato da punto o virgola. La scala proporzionale è limitata al 25%–400% e non si può combinare con assi separati. Puoi appoggiare il modello a terra dopo il ridimensionamento."));
            var exactAxisMode = new CheckBox { Content = T("Fit exact X, Y and Z dimensions (mm)", "Imposta le dimensioni esatte X, Y e Z (mm)") };
            AutomationProperties.SetAutomationId(exactAxisMode, "Chat_GLB_ExactAxisSizes_Enable");
            var exactAxisMm = new TextBox
            {
                Header = T("Exact dimensions: X; Y; Z (mm)", "Dimensioni esatte: X; Y; Z (mm)"),
                PlaceholderText = T("82.5; 37; 64", "82,5; 37; 64"), MaxLength = 32, Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(exactAxisMm, "Chat_GLB_ExactAxisSizes_Millimetres");
            AutomationProperties.SetHelpText(exactAxisMm, T(
                "Use three dimensions from 1 to 1000000 mm, with at most one decimal each. Requires zero model rotation and a scale from 25% to 400% on every axis. The requested dimensions are never adjusted to fit.",
                "Inserisci tre dimensioni da 1 a 1000000 mm, con al massimo un decimale ciascuna. La rotazione deve essere zero e la scala tra il 25% e il 400% su ogni asse. Le dimensioni richieste non vengono adattate per rientrare nei limiti."));
            var separateAxes = new CheckBox { Content = T("Scale X, Y and Z separately before rotation",
                "Ridimensiona X, Y e Z separatamente prima della rotazione") };
            AutomationProperties.SetAutomationId(separateAxes, "Chat_GLB_IndependentScale");
            var axes = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
            Slider xScale = AxisScale("X"), yScale = AxisScale("Y"), zScale = AxisScale("Z");
            axes.Children.Add(xScale); axes.Children.Add(yScale); axes.Children.Add(zScale);
            bool axesInitialized = false, resettingModel = false;
            GlbEditDraft? lastReviewedDraft = null;
            long reviewVersion = 0;
            var ground = new CheckBox { Content = T("Place on the ground plane (Y = 0)", "Appoggia sul piano a terra (Y = 0)") };
            AutomationProperties.SetAutomationId(ground, "Chat_GLB_GroundModel");
            var boundsPivot = new CheckBox
            {
                Content = T("Rotate and resize around the model’s bounds center",
                    "Ruota e ridimensiona attorno al centro dell’ingombro")
            };
            AutomationProperties.SetAutomationId(boundsPivot, "Chat_GLB_BoundsPivot");
            AutomationProperties.SetHelpText(boundsPivot, T("Use the center of the visible geometry as the pivot instead of the world origin. Unavailable with ground placement.",
                "Usa il centro della geometria visibile come perno anziché l’origine. Non disponibile insieme all’appoggio a terra."));
            var keepGroundXZ = new CheckBox
            {
                Content = T("Keep X and Z positions instead of centering",
                    "Mantieni le coordinate X e Z invece di centrare il modello"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(keepGroundXZ, "Chat_GLB_KeepGroundXZ");
            var centerXZ = new CheckBox
            {
                Content = T("Center X and Z without grounding", "Centra X e Z senza appoggiare a terra")
            };
            AutomationProperties.SetAutomationId(centerXZ, "Chat_GLB_CenterXZ");
            AutomationProperties.SetHelpText(centerXZ, T(
                "After scale and rotation, center X and Z while keeping Y, then apply any explicit offset. Cannot be combined with grounding or the bounds-center pivot.",
                "Dopo scala e rotazione, centra X e Z mantenendo Y, poi applica l’eventuale spostamento. Non combinabile con l’appoggio a terra o con il perno al centro dell’ingombro."));
            var displacement = new StackPanel { Spacing = 4 };
            displacement.Children.Add(new TextBlock
            {
                Text = T("Move the model after scaling, rotation and ground placement. Use metres from −1000 to 1000 per axis; enter up to three decimals with a point or comma, without grouping.",
                    "Sposta il modello dopo scala, rotazione e appoggio a terra. Usa metri da −1000 a 1000 per asse, con fino a tre decimali separati da punto o virgola, senza separatori delle migliaia."),
                TextWrapping = TextWrapping.Wrap
            });
            TextBox xOffset = AxisOffset("X"), yOffset = AxisOffset("Y"), zOffset = AxisOffset("Z");
            displacement.Children.Add(xOffset); displacement.Children.Add(yOffset); displacement.Children.Add(zOffset);
            var review = new Button { Content = T("Preview model change", "Anteprima modifica modello"), IsEnabled = false };
            var resetModel = new Button { Content = T("Reset model changes", "Annulla modifiche al modello"), IsEnabled = false };
            AutomationProperties.SetAutomationId(resetModel, "Chat_GLB_Orientation_ResetModel");
            AutomationProperties.SetHelpText(resetModel, T(
                "Discard model edits and the pending copy. This does not reset the original camera or save a file.",
                "Annulla le modifiche al modello e scarta la copia in preparazione. Non reimposta la vista originale e non salva il file."));
            var restoreDraft = new Button
            {
                Content = T("Restore last reviewed settings", "Ripristina ultime impostazioni verificate"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(restoreDraft, "Chat_GLB_RestoreReviewedSettings");
            AutomationProperties.SetHelpText(restoreDraft, T(
                "Restore the last successfully previewed settings. Preview the restored settings again before saving a copy.",
                "Ripristina le impostazioni dell’ultima anteprima riuscita. Controlla di nuovo l’anteprima prima di salvare una copia."));
            AutomationProperties.SetAutomationId(yaw, "Chat_GLB_Orientation_Yaw");
            AutomationProperties.SetAutomationId(pitch, "Chat_GLB_Orientation_Pitch");
            AutomationProperties.SetAutomationId(roll, "Chat_GLB_Orientation_Roll");
            AutomationProperties.SetAutomationId(review, "Chat_GLB_Orientation_Preview");
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = T("View controls do not edit the file. Set the model angles, size or position below, preview the change, then save a separate copy.",
                "I comandi della vista non modificano il file. Imposta orientamento, dimensione o posizione del modello, verifica l’anteprima e salva una copia separata.") };
            content.Children.Add(status); content.Children.Add(yaw); content.Children.Add(pitch);
            content.Children.Add(halfTurnX); content.Children.Add(roll);
            content.Children.Add(exactAngles); content.Children.Add(applyAngles); content.Children.Add(angleFeedback);
            exactAngles.TextChanged += (_, _) => Invalidate();
            applyAngles.Click += (_, _) => ApplyExactAngles();
            content.Children.Add(targetMode); content.Children.Add(targetAxis); content.Children.Add(targetMm); content.Children.Add(separateAxes);
            content.Children.Add(scale); content.Children.Add(axes);
            content.Children.Add(exactAxisMode); content.Children.Add(exactAxisMm);
            content.Children.Add(boundsPivot); content.Children.Add(ground); content.Children.Add(keepGroundXZ); content.Children.Add(centerXZ); content.Children.Add(displacement); content.Children.Add(review);
            content.Children.Add(restoreDraft);
            content.Children.Add(resetModel);
            restoreDraft.Click += (_, _) => RestoreReviewedSettings();
            resetModel.Click += (_, _) => ResetModelChanges();
            foreach (TextBox axis in new[] { xOffset, yOffset, zOffset })
                axis.TextChanged += (_, _) => Invalidate();
            targetMode.Checked += (_, _) => ScaleModeChanged();
            targetMode.Unchecked += (_, _) => ScaleModeChanged();
            targetMm.TextChanged += (_, _) => Invalidate();
            exactAxisMode.Checked += (_, _) => ScaleModeChanged();
            exactAxisMode.Unchecked += (_, _) => ScaleModeChanged();
            exactAxisMm.TextChanged += (_, _) => Invalidate();
            targetAxis.SelectionChanged += (_, _) => Invalidate();
            separateAxes.Checked += (_, _) => ScaleModeChanged();
            separateAxes.Unchecked += (_, _) => ScaleModeChanged();
            foreach ((string axis, Slider slider) in new[] { ("X", xScale), ("Y", yScale), ("Z", zScale) })
            {
                slider.ValueChanged += (_, _) =>
                {
                    slider.Header = axis + ": " + (int)slider.Value + "%";
                    Invalidate();
                };
            }
            yaw.ValueChanged += (_, _) => Invalidate();
            pitch.ValueChanged += (_, _) => Invalidate();
            roll.ValueChanged += (_, _) => Invalidate();
            ground.Checked += (_, _) => GroundModeChanged();
            ground.Unchecked += (_, _) => GroundModeChanged();
            keepGroundXZ.Checked += (_, _) => Invalidate();
            keepGroundXZ.Unchecked += (_, _) => Invalidate();
            centerXZ.Checked += (_, _) => Invalidate();
            centerXZ.Unchecked += (_, _) => Invalidate();
            boundsPivot.Checked += (_, _) => PivotModeChanged();
            boundsPivot.Unchecked += (_, _) => PivotModeChanged();
            scale.ValueChanged += (_, _) =>
            {
                scale.Header = ScaleLabel((int)scale.Value);
                Invalidate();
            };
            var partMove = new Button { Content = T("Review offsets on selected part only", "Verifica spostamento solo della parte selezionata"),
                IsEnabled = false };
            AutomationProperties.SetAutomationId(partMove, "Chat_GLB_ReviewPartMove");
            AutomationProperties.SetHelpText(partMove, T("Uses only the X, Y and Z offsets, not any other draft edits. Requires an independent part.",
                "Usa solo gli spostamenti X, Y e Z, non le altre modifiche della bozza. Serve una parte indipendente."));
            if (partChoice is not null)
            {
                content.Children.Insert(content.Children.IndexOf(displacement) + 1, partMove);
                partChoice.SelectionChanged += (_, _) => { Invalidate(); UpdatePartMove(); };
            }
            foreach (TextBox axis in new[] { xOffset, yOffset, zOffset })
                axis.TextChanged += (_, _) => UpdatePartMove();

            GlbPreviewPart? SelectedMovePart() =>
                partChoice is not null && (uint)partChoice.SelectedIndex < (uint)parts.Length
                    && parts[partChoice.SelectedIndex].Descriptor is { NodeIndex: not null, PrimitiveIndex: 0 } selected ? selected : null;

            void UpdatePartMove() => partMove.IsEnabled = !closed && !busy && StillHere() && SelectedMovePart() is not null
                && TryOffset(out var value) && !value.IsIdentity;

            var partTurnChoice = new ComboBox
            {
                Header = T("Selected part: local axis and quarter-turn", "Parte selezionata: asse locale e quarto di giro")
            };
            AutomationProperties.SetAutomationId(partTurnChoice, "Chat_GLB_PartQuarterTurn_Axis");
            foreach (string axis in new[] { "X", "Y", "Z" })
            {
                partTurnChoice.Items.Add(axis + " +90°");
                partTurnChoice.Items.Add(axis + " −90°");
            }
            var partTurn = new Button
            {
                Content = T("Review quarter-turn on selected part only", "Verifica quarto di giro solo sulla parte selezionata"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(partTurn, "Chat_GLB_ReviewPartQuarterTurn");
            AutomationProperties.SetHelpText(partTurn, T(
                "Turns the independent part around its own node origin and local axis. No model or offset draft changes are included.",
                "Ruota la parte indipendente attorno all’origine del suo nodo e al suo asse locale. Non applica altre modifiche al modello o agli spostamenti."));
            if (partChoice is not null)
            {
                int afterMove = content.Children.IndexOf(partMove) + 1;
                content.Children.Insert(afterMove, partTurnChoice);
                content.Children.Insert(afterMove + 1, partTurn);
                partChoice.SelectionChanged += (_, _) => UpdatePartQuarterTurn();
                partTurnChoice.SelectionChanged += (_, _) => { Invalidate(); UpdatePartQuarterTurn(); };
            }
            partMove.Click += async (_, _) =>
            {
                if (closed || busy || !StillHere() || !session.CanSaveGlbCopy(owner) || SelectedMovePart() is not { } selected
                    || !TryOffset(out var offset) || offset.IsIdentity) return;
                Invalidate();
                long requested = reviewVersion;
                bool InputsMatch() => requested == reviewVersion && SelectedMovePart() == selected
                    && TryOffset(out var current) && current == offset;
                busy = true;
                SetEditControlsEnabled(false);
                review.IsEnabled = false;
                try
                {
                    var candidate = await Task.Run(() => LocalGlbMaterialCopy.ReviewPartMove(source, selected, offset, editToken), editToken);
                    if (closed || !StillHere() || !InputsMatch() || !session.CanSaveGlbCopy(owner)) return;
                    var next = LocalGlbPreviewPanel.CreateInteractive(candidate.View, T, "Chat_GLB_Local",
                        comparisonOriginal: original, initialCamera: activePreview.ReadCamera(), ownsPreview: StillHere);
                    viewportHolder.Children.Clear();
                    viewportHolder.Children.Add(next.Panel);
                    activePreview = next;
                    revised = candidate.Bytes;
                    matchesReview = InputsMatch;
                    dialog.IsPrimaryButtonEnabled = true;
                    status.Text = T($"Only the selected part moved (X: {offset.X}, Y: {offset.Y}, Z: {offset.Z} mm). No other draft changes are included.",
                        $"È stata spostata solo la parte selezionata (X: {offset.X}, Y: {offset.Y}, Z: {offset.Z} mm). Nessun’altra modifica della bozza è inclusa.");
                }
                catch (OperationCanceledException) when (editToken.IsCancellationRequested) { }
                catch (Exception ex) when (GlbError(ex))
                {
                    if (!closed && StillHere() && InputsMatch())
                        status.Text = T("This part cannot be moved independently at the requested precision. No copy was prepared.",
                            "Impossibile spostare questa parte in modo indipendente alla precisione richiesta. Nessuna copia preparata.");
                }
                finally
                {
                    busy = false;
                    if (!closed && StillHere())
                    {
                        SetEditControlsEnabled(true);
                        review.IsEnabled = HasChanges();
                    }
                }
            };

            LocalGlbMaterialCopy.PartQuarterTurn? SelectedPartTurn() =>
                LocalGlbMaterialCopy.PartQuarterTurn.FromChoice(partTurnChoice.SelectedIndex);
            void UpdatePartQuarterTurn() => partTurn.IsEnabled = !closed && !busy && StillHere()
                && SelectedMovePart() is not null && SelectedPartTurn() is not null;

            partTurn.Click += async (_, _) =>
            {
                if (closed || busy || !StillHere() || !session.CanSaveGlbCopy(owner) || SelectedMovePart() is not { } selected
                    || SelectedPartTurn() is not { } turn) return;
                Invalidate();
                long requested = reviewVersion;
                bool InputsMatch() => requested == reviewVersion && SelectedMovePart() == selected && SelectedPartTurn() == turn;
                busy = true;
                SetEditControlsEnabled(false);
                review.IsEnabled = false;
                try
                {
                    var candidate = await Task.Run(() => LocalGlbMaterialCopy.ReviewPartQuarterTurn(source, selected, turn, editToken), editToken);
                    if (closed || !StillHere() || !InputsMatch() || !session.CanSaveGlbCopy(owner)) return;
                    var next = LocalGlbPreviewPanel.CreateInteractive(candidate.View, T, "Chat_GLB_Local",
                        comparisonOriginal: original, initialCamera: activePreview.ReadCamera(), ownsPreview: StillHere);
                    viewportHolder.Children.Clear();
                    viewportHolder.Children.Add(next.Panel);
                    activePreview = next;
                    revised = candidate.Bytes;
                    matchesReview = InputsMatch;
                    dialog.IsPrimaryButtonEnabled = true;
                    status.Text = T($"Only this part turned {turn.AngleLabel} around its local {turn.AxisLabel} axis at its node origin. No other draft changes are included.",
                        $"È ruotata solo questa parte di {turn.AngleLabel} attorno al suo asse locale {turn.AxisLabel} presso l’origine del nodo. Nessun’altra modifica della bozza è inclusa.");
                }
                catch (OperationCanceledException) when (editToken.IsCancellationRequested) { }
                catch (Exception ex) when (GlbError(ex))
                {
                    if (!closed && StillHere() && InputsMatch())
                        status.Text = T("This part cannot be quarter-turned independently with this pivot. No copy was prepared.",
                            "Impossibile ruotare di un quarto di giro questa parte in modo indipendente su questo perno. Nessuna copia preparata.");
                }
                finally
                {
                    busy = false;
                    if (!closed && StillHere())
                    {
                        SetEditControlsEnabled(true);
                        review.IsEnabled = HasChanges();
                    }
                }
            };
            review.Click += async (_, _) =>
            {
                if (closed || busy || !StillHere() || !session.CanSaveGlbCopy(owner)) return;
                int y = (int)yaw.Value, p = (int)pitch.Value, r = (int)roll.Value;
                LocalGlbScalePercent percent = ReadScale();
                bool groundRequested = ground.IsChecked == true;
                bool keepXZRequested = KeepGroundXZ();
                bool useBoundsPivot = UsesBoundsPivot();
                bool centerXZRequested = CentersXZ();
                if (!TryOffset(out LocalGlbOffset offset) || !TryTarget(out LocalGlbTargetSize? target)
                    || !TryExactAxisSizes(out LocalGlbAxisSizes? exactSizes) || !HasChanges()) return;
                Invalidate();
                long requestedReview = reviewVersion;
                GlbEditDraft requestedDraft = CaptureDraft();
                bool InputsStillMatch() =>
                    reviewVersion == requestedReview && TryTarget(out LocalGlbTargetSize? currentTarget) && currentTarget == target
                    && TryExactAxisSizes(out LocalGlbAxisSizes? currentExactSizes) && currentExactSizes == exactSizes
                    && !((int)yaw.Value != y || (int)pitch.Value != p || (int)roll.Value != r
                        || ReadScale() != percent || (ground.IsChecked == true) != groundRequested
                        || KeepGroundXZ() != keepXZRequested || UsesBoundsPivot() != useBoundsPivot || CentersXZ() != centerXZRequested
                        || !TryOffset(out LocalGlbOffset currentOffset) || currentOffset != offset);
                busy = true;
                review.IsEnabled = false;
                SetEditControlsEnabled(false);
                revised = null;
                matchesReview = null;
                dialog.IsPrimaryButtonEnabled = false;
                status.Text = T("Verifying the model change…", "Verifica della modifica del modello…");
                try
                {
                    (byte[] newBytes, PrintableStlViewport scene, LocalGlbPlacement placement) = await Task.Run(() =>
                    {
                        byte[] result = LocalGlbOrientation.TransformCopy(source, y, p, percent, r, editToken, groundRequested,
                            offset, out LocalGlbPlacement bounds, keepGroundXZ: keepXZRequested, useBoundsPivot: useBoundsPivot,
                            targetSize: target, centerXZ: centerXZRequested, exactAxisSizes: exactSizes);
                        editToken.ThrowIfCancellationRequested();
                        return (result, LocalGlbPreview.Read(result), bounds);
                    }, editToken);
                    if (closed || !StillHere() || !session.CanSaveGlbCopy(owner)) return;
                    if (!InputsStillMatch())
                    {
                        Invalidate();
                        return;
                    }
                    // Use the view the user has now, even if they moved it
                    // while the independent model transform was being checked.
                    var nextPreview = LocalGlbPreviewPanel.CreateInteractive(scene, T, "Chat_GLB_Local",
                        comparisonOriginal: original, initialCamera: activePreview.ReadCamera(), ownsPreview: StillHere);
                    viewportHolder.Children.Clear();
                    viewportHolder.Children.Add(nextPreview.Panel);
                    activePreview = nextPreview;
                    revised = newBytes;
                    matchesReview = InputsStillMatch;
                    dialog.IsPrimaryButtonEnabled = true;
                    var before = LocalGlbPreview.ModelBoundsMetres(original);
                    var after = LocalGlbPreview.ModelBoundsMetres(scene);
                    string dimensions = $"{before.X:G4} × {before.Y:G4} × {before.Z:G4} → {after.X:G4} × {after.Y:G4} × {after.Z:G4} m";
                    status.Text = T("Verified bounds (X × Y × Z): ", "Ingombro verificato (X × Y × Z): ")
                        + dimensions + "\n";
                    if (target is { } reviewedTarget)
                    {
                        string dimension = reviewedTarget.Axis == LocalGlbTargetAxis.Longest
                            ? T("Longest dimension", "Dimensione maggiore")
                            : T($"{reviewedTarget.Axis} dimension", $"Dimensione {reviewedTarget.Axis}");
                        string requested = reviewedTarget.TargetMillimetres.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
                        string tolerance = (reviewedTarget.VerificationToleranceMetres * 1000).ToString("0.##",
                            System.Globalization.CultureInfo.InvariantCulture);
                        status.Text += T($"{dimension} verified within {tolerance} mm of {requested} mm.",
                            $"{dimension} verificata entro {tolerance.Replace('.', ',')} mm da {requested.Replace('.', ',')} mm.") + "\n";
                    }
                    if (exactSizes is { } exact)
                    {
                        string intended = $"{exact.X.TargetMillimetres:0.#} × {exact.Y.TargetMillimetres:0.#} × {exact.Z.TargetMillimetres:0.#}";
                        string decoded = $"{((double)placement.AfterMax.X - placement.AfterMin.X) * 1000:0.###} × "
                            + $"{((double)placement.AfterMax.Y - placement.AfterMin.Y) * 1000:0.###} × "
                            + $"{((double)placement.AfterMax.Z - placement.AfterMin.Z) * 1000:0.###}";
                        status.Text += T($"Requested X × Y × Z: {intended} mm. Verified from the preview copy’s geometry: {decoded} mm.",
                            $"X × Y × Z richiesti: {intended} mm. Verificati sulla geometria della copia in anteprima: {decoded} mm.") + "\n";
                    }
                    if (groundRequested)
                        status.Text += T("Ground placement was verified on the visible geometry before the requested offsets.",
                            "L’appoggio a terra è stato verificato sulla geometria visibile prima degli spostamenti richiesti.") + "\n";
                    if (centerXZRequested)
                        status.Text += T("X/Z centering verified before offsets. Centering did not move Y.",
                            "Centratura X/Z verificata prima degli spostamenti. La centratura non ha modificato Y.") + "\n";
                    status.Text += T("Model coordinates (X, Y, Z in metres), original → copy:",
                            "Coordinate del modello (X, Y, Z in metri), originale → copia:")
                        + "\n" + T("Minimum: ", "Minimo: ") + Coordinates(placement.BeforeMin) + " → " + Coordinates(placement.AfterMin)
                        + "\n" + T("Maximum: ", "Massimo: ") + Coordinates(placement.BeforeMax) + " → " + Coordinates(placement.AfterMax)
                        + "\n" + T("Use Keep model positions and switch versions to see the move. The coordinates above report both models’ verified bounds.",
                            "Attiva Mantieni le posizioni dei modelli e alterna le versioni per vedere lo spostamento. Le coordinate sopra riportano gli ingombri verificati dei due modelli.")
                        + "\n" + T("Save a new copy in this chat.", "Salva una nuova copia in questa chat.");
                    lastReviewedDraft = requestedDraft;
                }
                catch (OperationCanceledException) when (editToken.IsCancellationRequested) { }
                catch (Exception ex) when (GlbError(ex))
                {
                    if (!closed && StillHere()) status.Text = T("This model change cannot be verified. No file was changed.",
                        "Non è stato possibile verificare la modifica. Nessun file è stato modificato.");
                }
                finally
                {
                    busy = false;
                    if (!closed && StillHere())
                    {
                        SetEditControlsEnabled(true);
                        review.IsEnabled = revised == null && HasChanges();
                    }
                }
            };
            GlbPreviewPart? SelectedColorPart()
            {
                if (partChoice is null || (uint)partChoice.SelectedIndex >= (uint)parts.Length) return null;
                var part = parts[partChoice.SelectedIndex].Descriptor;
                // Shared plain materials can be isolated in a reviewed copy.
                // The exact mesh, material and geometry checks happen before the save action.
                return part.NodeIndex.HasValue && part.MaterialIndex.HasValue ? part : null;
            }

            void UpdateColorControls()
            {
                bool eligible = SelectedColorPart() is not null;
                colorChoice.Visibility = includeTransform.Visibility = colorReview.Visibility =
                    eligible ? Visibility.Visible : Visibility.Collapsed;
                includeTransform.IsEnabled = eligible && !busy;
                bool include = includeTransform.IsChecked == true;
                colorReview.Content = include
                    ? T("Review transformed and recolored copy", "Verifica copia trasformata e ricolorata")
                    : T("Review color-only copy", "Verifica copia con solo il nuovo colore");
                colorReview.IsEnabled = eligible && !busy && !HasUnappliedAngles() && (!include || HasChanges())
                    && LocalGlbMaterialCopy.Color.TryPreset(colorChoice.SelectedIndex, out _);
            }

            void ColorInputsChanged()
            {
                if (closed || !StillHere()) return;
                Invalidate();
                UpdateColorControls();
            }

            if (partChoice is not null) partChoice.SelectionChanged += (_, _) => ColorInputsChanged();
            colorChoice.SelectionChanged += (_, _) => ColorInputsChanged();
            includeTransform.Checked += (_, _) => ColorInputsChanged();
            includeTransform.Unchecked += (_, _) => ColorInputsChanged();
            colorReview.Click += async (_, _) =>
            {
                if (closed || busy || HasUnappliedAngles() || !StillHere() || !session.CanSaveGlbCopy(owner)
                    || SelectedColorPart() is not { } part
                    || !LocalGlbMaterialCopy.Color.TryPreset(colorChoice.SelectedIndex, out var color)) return;
                bool include = includeTransform.IsChecked == true;
                GlbEditDraft geometryDraft = CaptureDraft();
                LocalGlbMaterialCopy.GeometryEdit? geometry = null;
                if (include)
                {
                    if (!HasChanges() || !TryOffset(out var offset) || !TryTarget(out var target)
                        || !TryExactAxisSizes(out var exactSizes)) return;
                    geometry = new((int)yaw.Value, (int)pitch.Value, (int)roll.Value, ReadScale(),
                        ground.IsChecked == true, offset, KeepGroundXZ(), UsesBoundsPivot(), target, CentersXZ(), exactSizes);
                }
                Invalidate();
                long requestedReview = reviewVersion;
                bool InputsMatch() => requestedReview == reviewVersion && SelectedColorPart() == part
                    && (includeTransform.IsChecked == true) == include
                    && (!include || (!HasUnappliedAngles() && CaptureDraft() == geometryDraft))
                    && LocalGlbMaterialCopy.Color.TryPreset(colorChoice.SelectedIndex, out var current) && current == color;
                busy = true;
                SetEditControlsEnabled(false);
                review.IsEnabled = false;
                UpdateColorControls();
                try
                {
                    var candidate = await Task.Run(() => geometry is { } edit
                        ? LocalGlbMaterialCopy.ReviewTransformed(source, part, color, edit, editToken)
                        : LocalGlbMaterialCopy.Review(source, part, color, editToken), editToken);
                    if (closed || !StillHere() || !InputsMatch() || !session.CanSaveGlbCopy(owner)) return;
                    var next = LocalGlbPreviewPanel.CreateInteractive(candidate.View, T, "Chat_GLB_Local",
                        comparisonOriginal: original, initialCamera: activePreview.ReadCamera(), ownsPreview: StillHere);
                    viewportHolder.Children.Clear();
                    viewportHolder.Children.Add(next.Panel);
                    activePreview = next;
                    revised = candidate.Bytes;
                    matchesReview = InputsMatch;
                    dialog.IsPrimaryButtonEnabled = true;
                    if (include)
                    {
                        lastReviewedDraft = geometryDraft;
                        var bounds = LocalGlbPreview.ModelBoundsMetres(candidate.View);
                        colorHelp.Text = T($"The reviewed copy includes the model transform and the new color for this part. Verified bounds (X × Y × Z): {bounds.X:G4} × {bounds.Y:G4} × {bounds.Z:G4} m. Wire colors are accents, not a textured render.",
                            $"La copia verificata include la trasformazione del modello e il nuovo colore di questa parte. Ingombro verificato (X × Y × Z): {bounds.X:G4} × {bounds.Y:G4} × {bounds.Z:G4} m. I colori dei contorni sono indicativi, non una resa con texture.");
                    }
                    else colorHelp.Text = T($"Material index {part.MaterialIndex}, linear RGBA: {candidate.Original} → {color}. Geometry changes are not included. Wire colors are accents, not a textured render.",
                        $"Indice materiale {part.MaterialIndex}, RGBA lineare: {candidate.Original} → {color}. Nessuna modifica alla geometria. I colori dei contorni sono indicativi, non una resa con texture.");
                }
                catch (OperationCanceledException) when (editToken.IsCancellationRequested) { }
                catch (Exception ex) when (GlbError(ex))
                {
                    if (!closed && StillHere() && InputsMatch())
                        colorHelp.Text = T("The selected material is shared, unsupported, or unchanged. No copy was prepared.",
                            "Il materiale selezionato è condiviso, non supportato o invariato. Nessuna copia preparata.");
                }
                finally
                {
                    busy = false;
                    if (!closed && StillHere())
                    {
                        SetEditControlsEnabled(true);
                        review.IsEnabled = HasChanges();
                        UpdateColorControls();
                    }
                }
            };

            string ScaleLabel(int percent) => UsesBoundsPivot()
                ? T($"Model scale from bounds center: {percent}%", $"Scala del modello dal centro dell’ingombro: {percent}%")
                : T($"Model scale from origin: {percent}%", $"Scala del modello dall’origine: {percent}%");
            Slider AxisScale(string axis)
            {
                var slider = new Slider { Minimum = LocalGlbOrientation.MinimumScalePercent,
                    Maximum = LocalGlbOrientation.MaximumScalePercent, Value = 100, StepFrequency = 5, Header = axis + ": 100%" };
                AutomationProperties.SetAutomationId(slider, "Chat_GLB_ModelScale_" + axis);
                return slider;
            }

            static string Coordinates(Vector3 value) =>
                FormattableString.Invariant($"({value.X:G9}, {value.Y:G9}, {value.Z:G9})");

            TextBox AxisOffset(string axis)
            {
                var field = new TextBox { Header = T($"Model offset {axis} (m)", $"Spostamento modello {axis} (m)"),
                    Text = "0", MaxLength = 10 };
                AutomationProperties.SetAutomationId(field, "Chat_GLB_ModelOffset_" + axis);
                return field;
            }

            bool TryOffset(out LocalGlbOffset value) =>
                LocalGlbOffset.TryParse(xOffset.Text, yOffset.Text, zOffset.Text, out value);

            bool TryTarget(out LocalGlbTargetSize? target)
            {
                target = null;
                if (targetMode.IsChecked != true) return true;
                if (separateAxes.IsChecked == true
                    || targetAxis.SelectedIndex is < 0 or > 3
                    || !LocalGlbTargetSize.TryParse(targetMm.Text, out LocalGlbTargetSize parsed))
                    return false;
                target = parsed with { Axis = (LocalGlbTargetAxis)targetAxis.SelectedIndex };
                return true;
            }

            bool TryExactAxisSizes(out LocalGlbAxisSizes? sizes)
            {
                sizes = null;
                if (exactAxisMode.IsChecked != true) return true;
                if (targetMode.IsChecked == true || separateAxes.IsChecked == true || yaw.Value != 0 || pitch.Value != 0 || roll.Value != 0
                    || !LocalGlbAxisSizes.TryParse(exactAxisMm.Text, out LocalGlbAxisSizes parsed))
                    return false;
                sizes = parsed;
                return true;
            }

            LocalGlbScalePercent ReadScale() => targetMode.IsChecked == true || exactAxisMode.IsChecked == true ? LocalGlbScalePercent.Uniform(100)
                : separateAxes.IsChecked == true ? new((int)xScale.Value, (int)yScale.Value, (int)zScale.Value)
                : LocalGlbScalePercent.Uniform((int)scale.Value);

            void ScaleModeChanged()
            {
                bool separate = separateAxes.IsChecked == true;
                if (separate && !axesInitialized)
                {
                    axesInitialized = true;
                    xScale.Value = yScale.Value = zScale.Value = scale.Value;
                }
                bool sized = targetMode.IsChecked == true;
                targetAxis.Visibility = targetMm.Visibility = sized ? Visibility.Visible : Visibility.Collapsed;
                bool exact = exactAxisMode.IsChecked == true;
                exactAxisMm.Visibility = exact ? Visibility.Visible : Visibility.Collapsed;
                axes.Visibility = !sized && !exact && separate ? Visibility.Visible : Visibility.Collapsed;
                scale.Visibility = !sized && !exact && !separate ? Visibility.Visible : Visibility.Collapsed;
                UpdateExactAxisControlAvailability(!busy);
                Invalidate();
            }

            void UpdateExactAxisControlAvailability(bool enabled)
            {
                bool exact = exactAxisMode.IsChecked == true;
                exactAxisMode.IsEnabled = enabled && targetMode.IsChecked != true && separateAxes.IsChecked != true;
                targetMode.IsEnabled = separateAxes.IsEnabled = enabled && !exact;
                exactAxisMm.IsEnabled = enabled && exact;
            }

            bool KeepGroundXZ() => ground.IsChecked == true && keepGroundXZ.IsChecked == true;
            bool UsesBoundsPivot() => ground.IsChecked != true && boundsPivot.IsChecked == true;
            bool CanCenterXZ() => ground.IsChecked != true && !UsesBoundsPivot();
            bool CentersXZ() => CanCenterXZ() && centerXZ.IsChecked == true;

            void PivotModeChanged()
            {
                centerXZ.IsEnabled = !busy && CanCenterXZ();
                scale.Header = ScaleLabel((int)scale.Value);
                Invalidate();
            }

            void GroundModeChanged()
            {
                keepGroundXZ.IsEnabled = !busy && ground.IsChecked == true;
                boundsPivot.IsEnabled = !busy && ground.IsChecked != true;
                PivotModeChanged();
            }

            void SetEditControlsEnabled(bool enabled)
            {
                if (partChoice is not null) partChoice.IsEnabled = enabled;
                colorChoice.IsEnabled = enabled;
                UpdateColorControls();
                UpdatePartMove();
                partTurnChoice.IsEnabled = enabled;
                UpdatePartQuarterTurn();
                resetModel.IsEnabled = enabled && HasPendingModelEdits();
                restoreDraft.IsEnabled = enabled && CanRestoreDraft();
                keepGroundXZ.IsEnabled = enabled && ground.IsChecked == true;
                boundsPivot.IsEnabled = enabled && ground.IsChecked != true;
                centerXZ.IsEnabled = enabled && CanCenterXZ();
                yaw.IsEnabled = pitch.IsEnabled = roll.IsEnabled = halfTurnX.IsEnabled = scale.IsEnabled = ground.IsEnabled =
                    separateAxes.IsEnabled = xScale.IsEnabled = yScale.IsEnabled = zScale.IsEnabled =
                    targetMode.IsEnabled = targetMm.IsEnabled = targetAxis.IsEnabled = xOffset.IsEnabled = yOffset.IsEnabled = zOffset.IsEnabled = enabled;
                exactAngles.IsEnabled = applyAngles.IsEnabled = enabled;
                UpdateExactAxisControlAvailability(enabled);
            }

            bool HasUnappliedAngles() => exactAngles.Text.Length != 0;

            bool HasChanges() => !HasUnappliedAngles() && TryOffset(out LocalGlbOffset offset) && TryTarget(out LocalGlbTargetSize? target)
                && TryExactAxisSizes(out LocalGlbAxisSizes? exactSizes)
                && (target.HasValue || exactSizes.HasValue || (int)yaw.Value != 0 || (int)pitch.Value != 0 || (int)roll.Value != 0
                    || !ReadScale().IsIdentity || ground.IsChecked == true || CentersXZ() || !offset.IsIdentity);
            bool HasPendingModelEdits() => revised != null || lastReviewedDraft is not null || HasUnappliedAngles() || targetMode.IsChecked == true || targetMm.Text.Length != 0 || targetAxis.SelectedIndex != 0
                || exactAxisMode.IsChecked == true || exactAxisMm.Text.Length != 0
                || separateAxes.IsChecked == true || yaw.Value != 0 || pitch.Value != 0 || roll.Value != 0
                || scale.Value != 100 || xScale.Value != 100 || yScale.Value != 100 || zScale.Value != 100
                || ground.IsChecked == true || keepGroundXZ.IsChecked == true || boundsPivot.IsChecked == true || centerXZ.IsChecked == true
                || xOffset.Text != "0" || yOffset.Text != "0" || zOffset.Text != "0";

            GlbEditDraft CaptureDraft() => new(yaw.Value, pitch.Value, roll.Value, scale.Value,
                xScale.Value, yScale.Value, zScale.Value, axesInitialized, separateAxes.IsChecked == true,
                targetMode.IsChecked == true, targetMm.Text, targetAxis.SelectedIndex, exactAxisMode.IsChecked == true, exactAxisMm.Text,
                ground.IsChecked == true, keepGroundXZ.IsChecked == true,
                boundsPivot.IsChecked == true, centerXZ.IsChecked == true, xOffset.Text, yOffset.Text, zOffset.Text);

            bool CanRestoreDraft() => lastReviewedDraft is { } reviewed
                && (HasUnappliedAngles() || reviewed != CaptureDraft());

            void ApplyExactAngles()
            {
                if (closed || busy || resettingModel || !StillHere() || !session.CanSaveGlbCopy(owner)) return;
                if (!LocalGlbExactAngles.TryParse(exactAngles.Text, out var angles))
                {
                    angleFeedback.Text = T("Enter X; Y; Z as whole degrees from -180 to 180. No angles were changed.",
                        "Inserisci X; Y; Z in gradi interi da -180 a 180. Nessun angolo è stato modificato.");
                    return;
                }
                resettingModel = true;
                try
                {
                    pitch.Value = angles.X;
                    yaw.Value = angles.Y;
                    roll.Value = angles.Z;
                    exactAngles.Text = "";
                }
                finally { resettingModel = false; }
                Invalidate();
                angleFeedback.Text = T($"Model angles: X {angles.X}°, Y {angles.Y}°, Z {angles.Z}°.",
                    $"Angoli modello: X {angles.X}°, Y {angles.Y}°, Z {angles.Z}°.");
            }

            void RestoreReviewedSettings()
            {
                if (closed || busy || resettingModel || !StillHere() || !session.CanSaveGlbCopy(owner)
                    || lastReviewedDraft is not { } settings || !CanRestoreDraft()) return;
                resettingModel = true;
                try
                {
                    axesInitialized = settings.AxesInitialized;
                    targetMode.IsChecked = settings.TargetMode;
                    separateAxes.IsChecked = settings.Separate;
                    targetMm.Text = settings.Target;
                    targetAxis.SelectedIndex = settings.TargetAxisIndex;
                    exactAxisMode.IsChecked = settings.ExactAxisMode;
                    exactAxisMm.Text = settings.ExactAxisSizes;
                    yaw.Value = settings.Yaw; pitch.Value = settings.Pitch; roll.Value = settings.Roll;
                    exactAngles.Text = angleFeedback.Text = "";
                    scale.Value = settings.Scale;
                    xScale.Value = settings.XScale; yScale.Value = settings.YScale; zScale.Value = settings.ZScale;
                    xOffset.Text = settings.XOffset; yOffset.Text = settings.YOffset; zOffset.Text = settings.ZOffset;
                    ground.IsChecked = settings.Ground;
                    keepGroundXZ.IsChecked = settings.KeepGroundXZ;
                    boundsPivot.IsChecked = settings.BoundsPivot;
                    centerXZ.IsChecked = settings.CenterXZ;
                    ScaleModeChanged();
                }
                finally
                {
                    resettingModel = false;
                    GroundModeChanged(); // Invalidates all old preview and save authority.
                }
            }

            void ResetModelChanges()
            {
                if (closed || busy || resettingModel || !StillHere() || !session.CanSaveGlbCopy(owner) || !HasPendingModelEdits()) return;
                lastReviewedDraft = null;
                resettingModel = true;
                try
                {
                    targetMode.IsChecked = separateAxes.IsChecked = false;
                    exactAxisMode.IsChecked = false;
                    exactAxisMm.Text = string.Empty;
                    ground.IsChecked = keepGroundXZ.IsChecked = boundsPivot.IsChecked = centerXZ.IsChecked = false;
                    targetMm.Text = string.Empty;
                    targetAxis.SelectedIndex = 0;
                    xOffset.Text = yOffset.Text = zOffset.Text = "0";
                    yaw.Value = pitch.Value = roll.Value = 0;
                    exactAngles.Text = angleFeedback.Text = "";
                    scale.Value = xScale.Value = yScale.Value = zScale.Value = 100;
                    axesInitialized = false;
                    ScaleModeChanged();
                }
                finally
                {
                    resettingModel = false;
                    GroundModeChanged();
                }
            }

            void Invalidate()
            {
                if (resettingModel) return;
                reviewVersion++;
                colorHelp.Text = "";
                angleFeedback.Text = "";
                if (revised != null)
                {
                    originalPreview.ApplyCamera(activePreview.ReadCamera());
                    viewportHolder.Children.Clear();
                    viewportHolder.Children.Add(originalPanel);
                    activePreview = originalPreview;
                }
                revised = null;
                matchesReview = null;
                dialog.IsPrimaryButtonEnabled = false;
                review.IsEnabled = !busy && HasChanges();
                resetModel.IsEnabled = !busy && HasPendingModelEdits();
                restoreDraft.IsEnabled = !busy && CanRestoreDraft();
                UpdateColorControls();
                if (HasUnappliedAngles())
                {
                    status.Text = T("Apply or clear the entered angles before reviewing a copy.",
                        "Applica o cancella gli angoli inseriti prima di verificare una copia.");
                    return;
                }
                status.Text = !TryOffset(out _)
                    ? T("Enter a valid offset for all three axes before previewing.",
                        "Inserisci uno spostamento valido per tutti e tre gli assi prima di visualizzare l’anteprima.")
                    : !TryTarget(out _)
                        ? T("Use a size from 1 to 1000000 mm, with at most one decimal and without separate axes.",
                            "Usa una dimensione da 1 a 1000000 mm, con al massimo un decimale e senza assi separati.")
                    : !TryExactAxisSizes(out _)
                        ? T("Enter X; Y; Z in millimetres and set all model angles to zero. Use only one sizing mode.",
                            "Inserisci X; Y; Z in millimetri e imposta a zero tutti gli angoli. Usa una sola modalità di ridimensionamento.")
                    : HasChanges()
                        ? T("Preview the model change before saving.", "Visualizza la modifica del modello prima di salvare.")
                        : T("The original is unchanged.", "L’originale non è stato modificato.");
            }
        }
        if (!StillHere()) return;
        ContentDialogResult choice;
        setShowing(dialog);
        try { choice = await dialog.ShowAsync(); }
        finally
        {
            setShowing(null);
            closed = true;
            editLifetime.Cancel();
        }
        byte[]? reviewed = revised;
        if (choice != ContentDialogResult.Primary || reviewed == null || matchesReview?.Invoke() != true
            || !StillHere() || !session.CanSaveGlbCopy(owner))
            return;

        // Reobserve the exact source after consent and retain the same read handle
        // through copy publication. This does not claim independent native file-identity attestation.
        using FileStream? originalLease = await Task.Run(() => TryLeaseReviewedGlb(path, originalDigest, ct), ct);
        bool ReviewStillOwned() => StillHere() && matchesReview?.Invoke() == true && ReferenceEquals(revised, reviewed);
        if (!ReviewStillOwned() || !session.CanSaveGlbCopy(owner)) return;
        if (originalLease == null)
        {
            ShowTransientStatus(T("The original changed or cannot be reopened. No copy was saved.",
                "L’originale è cambiato o non può essere riaperto. Nessuna copia è stata salvata."));
            return;
        }
        if (!await session.SaveTransformedGlbCopyAsync(owner, reviewed, ReviewStillOwned, ct) && StillHere())
            ShowTransientStatus(T("The copy was not added to this chat.", "La copia non è stata aggiunta a questa chat."));
    }

    private static FileStream? TryLeaseReviewedGlb(string path, byte[] originalDigest, CancellationToken ct)
    {
        FileStream? lease = null;
        try
        {
            lease = OpenLocalGlb(path, ct);
            if (!ComputeGlbDigest(ReadLocalGlb(lease, ct), ct).AsSpan().SequenceEqual(originalDigest)) return null;
            FileStream verified = lease;
            lease = null; // Return custody to the UI operation through the save.
            return verified;
        }
        catch (Exception ex) when (GlbError(ex)) { return null; }
        finally { lease?.Dispose(); }
    }

    private const int LocalGlbReadBlockBytes = 64 * 1024;

    private static byte[] ReadLocalGlb(string path, CancellationToken ct)
    {
        using FileStream stream = OpenLocalGlb(path, ct);
        return ReadLocalGlb(stream, ct);
    }

    private static FileStream OpenLocalGlb(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("A local GLB is required.");
        path = Path.GetFullPath(path);
        if (path.Length < 4 || path[1] != ':' || path.IndexOf(':', 2) >= 0
            || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network
            || !string.Equals(Path.GetExtension(path), ".glb", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Use an ordinary local GLB path.");
        for (DirectoryInfo? directory = new(Path.GetDirectoryName(path)!); directory != null; directory = directory.Parent)
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("The selected directory is redirected.");
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("The selected file is redirected.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static byte[] ReadLocalGlb(FileStream stream, CancellationToken ct)
    {
        if (stream.Length is < 32 or > LocalGlbPreview.MaximumBytes)
            throw new InvalidDataException("The selected file is outside the preview size limit.");
        var bytes = new byte[(int)stream.Length];
        for (int offset = 0; offset < bytes.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int length = Math.Min(bytes.Length - offset, LocalGlbReadBlockBytes);
            stream.ReadExactly(bytes.AsSpan(offset, length));
            offset += length;
        }
        ct.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1) throw new InvalidDataException("The selected GLB changed while reading.");
        return bytes;
    }

    private static byte[] ComputeGlbDigest(byte[] bytes, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < bytes.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int length = Math.Min(bytes.Length - offset, LocalGlbReadBlockBytes);
            hash.AppendData(bytes.AsSpan(offset, length));
            offset += length;
        }
        ct.ThrowIfCancellationRequested();
        return hash.GetHashAndReset();
    }

    private void ShowGlbError() => ShowTransientStatus(T("Choose an ordinary local GLB with embedded geometry and supported size.",
        "Scegli un GLB locale con geometria incorporata e dimensioni supportate."));

    private static bool GlbError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or FormatException or OverflowException or JsonException
        or System.Runtime.InteropServices.COMException or NotSupportedException;
}
