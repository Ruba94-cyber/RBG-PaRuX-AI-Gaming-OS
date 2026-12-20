using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ShowPrintableViewportAsync(ChatMessage message)
    {
        using var scope = TryCapturePrintableRevision(message);
        if (scope == null || !scope.IsCurrent()) return;
        PrintableStlViewport scene;
        string actualSha;
        PrintableTopologyObservation topology;
        int? closedSurfaceShells;
        byte[]? gapSource;
        try
        {
            (scene, actualSha, topology, closedSurfaceShells, gapSource) = await Task.Run(
                () => ReadGeneratedViewport(scope.SourcePath, scope.SourceReceipt, scope.Token), scope.Token);
        }
        catch (OperationCanceledException) when (scope.Token.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("This STL cannot be opened in the local preview.", "Impossibile aprire questo STL nell’anteprima locale."));
            return;
        }

        if (!scope.IsCurrent()) return;

        const int width = 420, height = 288;
        var bitmap = new WriteableBitmap(width, height);
        var frame = new byte[width * height * 4];
        var image = new Image { Width = width, Height = height, Source = bitmap, Stretch = Stretch.Fill };
        AutomationProperties.SetAutomationId(image, "Chat_Printable_Viewport");
        AutomationProperties.SetName(image, T("Interactive STL wireframe", "Anteprima STL interattiva a reticolo"));
        var viewport = new Viewbox { MaxWidth = width, MaxHeight = height, Stretch = Stretch.Uniform, Child = image };
        var yaw = SliderFor("Chat_Printable_Yaw", T("Rotation", "Rotazione"), -180, 180, 35, 1);
        var pitch = SliderFor("Chat_Printable_Pitch", T("Tilt", "Inclinazione"), -89, 89, 55, 1);
        var zoom = SliderFor("Chat_Printable_Zoom", T("Zoom", "Zoom"), 0.65, 2.5, 1, 0.05);
        var reset = new Button { Content = T("Reset view", "Reimposta vista") };
        var top = new Button { Content = T("Top view", "Vista dall’alto") };
        AutomationProperties.SetAutomationId(top, "Chat_Printable_TopView");
        var elevations = new Button { Content = T("Other views", "Altre viste") };
        AutomationProperties.SetAutomationId(elevations, "Chat_Printable_ElevationViews");
        AutomationProperties.SetName(elevations, T("Front, rear, both sides and bottom views", "Viste frontale, posteriore, laterali e dal basso"));
        var elevationMenu = new MenuFlyout();
        var front = new MenuFlyoutItem { Text = T("Front view (X–Z)", "Vista frontale (X–Z)") };
        var rear = new MenuFlyoutItem { Text = T("Rear view (X–Z)", "Vista posteriore (X–Z)") };
        var side = new MenuFlyoutItem { Text = T("Side view (Y–Z)", "Vista laterale (Y–Z)") };
        var oppositeSide = new MenuFlyoutItem { Text = T("Opposite side view (Y–Z)", "Vista laterale opposta (Y–Z)") };
        var bottom = new MenuFlyoutItem { Text = T("Bottom view (X–Y)", "Vista dal basso (X–Y)") };
        AutomationProperties.SetAutomationId(bottom, "Chat_Printable_BottomView");
        AutomationProperties.SetAutomationId(front, "Chat_Printable_FrontView");
        AutomationProperties.SetAutomationId(rear, "Chat_Printable_RearView");
        AutomationProperties.SetAutomationId(side, "Chat_Printable_SideView");
        elevationMenu.Items.Add(front);
        elevationMenu.Items.Add(rear);
        elevationMenu.Items.Add(side);
        AutomationProperties.SetAutomationId(oppositeSide, "Chat_Printable_OppositeSideView");
        elevationMenu.Items.Add(oppositeSide);
        elevationMenu.Items.Add(bottom);
        elevations.Flyout = elevationMenu;
        bool canEdit = PrintableStlViewport.MatchesReceipt(scope.SourceReceipt, actualSha);
        var pick = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Content = T("Pick hole center", "Scegli il centro del foro"),
            IsEnabled = canEdit, Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(pick, "Chat_Printable_PickHole");
        var holeCursorButton = new Button
        {
            Content = T("Place hole center", "Posiziona centro del foro"),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(holeCursorButton, "Chat_Printable_HoleCursor");
        AutomationProperties.SetHelpText(holeCursorButton, T(
            "Use the arrow keys to move the crosshair, then Enter or Space to select the projected center. This does not drill a hole.",
            "Sposta il mirino con le frecce e premi Invio o Spazio per selezionare il centro proiettato. Il foro non viene ancora creato."));
        var ruler = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Content = T("Measure projected distance", "Misura distanza proiettata")
        };
        AutomationProperties.SetAutomationId(ruler, "Chat_Printable_XYRuler");
        AutomationProperties.SetHelpText(ruler, T("Select two points in Top, Front, Rear, either Side or Bottom view. Measures only the visible projection, not the surface.",
            "Scegli due punti nella vista dall’alto, frontale, posteriore, laterale o dal basso. Misura solo la proiezione visibile, non la superficie."));
        var rulerCursorButton = new Button
        {
            Content = T("Place ruler point", "Posiziona punto di misura"),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(rulerCursorButton, "Chat_Printable_RulerCursor");
        AutomationProperties.SetHelpText(rulerCursorButton, T("Use the arrow keys to move the crosshair, Home to return it to the model center, then Enter or Space to select the projected point. Backspace removes the last point.",
            "Sposta il mirino con le frecce, premi Home per riportarlo al centro del modello, poi Invio o Spazio per selezionare il punto proiettato. Backspace rimuove l’ultimo punto."));
        var undoRulerPoint = new Button
        {
            Content = T("Undo last ruler point", "Annulla ultimo punto di misura"),
            IsEnabled = false,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(undoRulerPoint, "Chat_Printable_UndoRulerPoint");
        var flipRulerView = new Button
        {
            Content = T("Flip view, keep ruler points", "Capovolgi la vista e mantieni i punti"),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(flipRulerView, "Chat_Printable_FlipRulerView");
        AutomationProperties.SetHelpText(flipRulerView, T(
            "Show the opposite side of the same plane. Ruler points stay projected, not attached to the surface.",
            "Mostra il lato opposto dello stesso piano. I punti restano proiettati, non ancorati alla superficie."));
        var measurement = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(measurement, "Chat_Printable_XYRuler_Result");
        var move = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = T("Move view", "Sposta vista") };
        AutomationProperties.SetAutomationId(move, "Chat_Printable_MoveView");
        AutomationProperties.SetHelpText(move, T("Turn on, then drag the model or use arrow keys here.",
            "Attiva, poi trascina il modello o usa qui i tasti freccia."));
        var selection = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(reset);
        toolbar.Children.Add(top);
        toolbar.Children.Add(elevations);
        toolbar.Children.Add(move);

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(viewport);
        content.Children.Add(toolbar);
        content.Children.Add(pick);
        content.Children.Add(holeCursorButton);
        content.Children.Add(selection);
        content.Children.Add(ruler);
        content.Children.Add(rulerCursorButton);
        content.Children.Add(undoRulerPoint);
        content.Children.Add(flipRulerView);
        content.Children.Add(measurement);
        content.Children.Add(yaw);
        content.Children.Add(pitch);
        content.Children.Add(zoom);
        string size = FormattableString.Invariant($"{scene.SizeMm.X:0.#} × {scene.SizeMm.Y:0.#} × {scene.SizeMm.Z:0.#} mm");
        content.Children.Add(new TextBlock
        {
            Text = size + " · " + T("Drag to rotate or turn on Move view to pan. The original stays unchanged.",
                "Trascina per ruotare oppure attiva Sposta vista. L’originale non cambia."),
            TextWrapping = TextWrapping.Wrap
        });
        bool closed = false;
        if (canEdit)
        {
            string tolerance = PrintableStlViewport.BedToleranceMm.ToString("0.00");
            string bed = scene.BedFaceProjectionMm2 switch
            {
                null => T("The mesh base is outside the Z=0 measurement band.",
                    "La base della mesh è fuori dalla fascia di misura attorno a Z=0."),
                0 => T("No measurable downward face at the build plane.",
                    "Nessuna faccia inferiore misurabile sul piano di stampa."),
                double area => T($"Downward face projections near Z=0: {area:0.##} mm².",
                    $"Proiezioni delle facce inferiori vicino a Z=0: {area:0.##} mm².")
            };
            var bedMeasure = new TextBlock
            {
                Text = bed + " " + T($"Tolerance: ±{tolerance} mm on all vertices. This is not a printability check.",
                    $"Tolleranza: ±{tolerance} mm su tutti i vertici. Non è una verifica di stampabilità."),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(bedMeasure, "Chat_Printable_BedFaceProjection");
            content.Children.Add(bedMeasure);
            string topologyText = topology switch
            {
                PrintableTopologyObservation.Closed => T("Closed surface and consistent winding verified on this STL.",
                    "Superficie chiusa e orientamento coerente verificati su questo STL."),
                PrintableTopologyObservation.Issue => T("This STL did not pass the closed-surface check.",
                    "Questo STL non ha superato la verifica della superficie chiusa."),
                _ => T("Closed-surface check not run for this mesh.", "Verifica della superficie chiusa non eseguita per questa mesh.")
            };
            var topologyMeasure = new TextBlock
            {
                Text = topologyText + (closedSurfaceShells is int shells
                    ? " " + T($"Separate closed surface shells: {shells}.", $"Superfici chiuse distinte: {shells}.")
                    : "") + " " + T("This check does not verify solid intersections or printability.",
                    "Questa verifica non controlla le intersezioni dei solidi o la stampabilità."),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(topologyMeasure, "Chat_Printable_TopologyObservation");
            content.Children.Add(topologyMeasure);
            if (scene.MeshSurfaceAreaMm2 is double surfaceArea)
            {
                string volume = scene.ObservedSingleShellVolumeMm3(topology, closedSurfaceShells) is double volumeMm3
                    ? T($"Single-shell signed volume magnitude: {volumeMm3 / 1000:G5} cm³.",
                        $"Valore assoluto del volume orientato del guscio: {volumeMm3 / 1000:G5} cm³.")
                    : T("Volume unavailable: requires one verified closed shell with nonzero signed volume.",
                        "Volume non disponibile: serve un solo guscio chiuso verificato con volume orientato non nullo.");
                var measures = new TextBlock
                {
                    Text = T($"Total triangle area: {surfaceArea:G5} mm².",
                        $"Area totale dei triangoli: {surfaceArea:G5} mm².") + " " + volume + " " +
                        T("Geometric measures only; not a filament estimate.", "Solo misure geometriche: non stimano il filamento."),
                    TextWrapping = TextWrapping.Wrap
                };
                AutomationProperties.SetAutomationId(measures, "Chat_Printable_SurfaceAndVolume");
                content.Children.Add(measures);
            }
            content.Children.Add(BuildPrintableVolumeReview(scene, () => !closed && scope.IsCurrent()));
            if (gapSource is not null)
                content.Children.Add(BuildPrintableGapReview(scene, gapSource, () => !closed && scope.IsCurrent(), scope.Token));
        }
        else
        {
            var readOnly = new TextBlock
            {
                Text = T("This preview is read-only because the exact original STL could not be verified. You can still rotate and measure the projection.",
                    "Questa anteprima è in sola lettura perché non è stato possibile verificare l’STL originale. Puoi comunque ruotare il modello e misurarne la proiezione."),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(readOnly, "Chat_Printable_ReadOnlyReason");
            content.Children.Add(readOnly);
        }
        var dialog = new ContentDialog
        {
            XamlRoot = scope.Root,
            Title = canEdit ? T("Inspect and edit this STL", "Esamina e modifica questo STL")
                : T("Inspect this STL", "Esamina questo STL"),
            Content = new ScrollViewer { Content = content, MaxHeight = 480,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = canEdit ? T("Add a hole…", "Aggiungi un foro…") : string.Empty,
            IsPrimaryButtonEnabled = canEdit,
            SecondaryButtonText = canEdit ? T("Change height…", "Modifica altezza…") : string.Empty,
            IsSecondaryButtonEnabled = canEdit,
            CloseButtonText = T("Done", "Fine"),
            DefaultButton = ContentDialogButton.Close
        };

        bool pending = false;
        uint? pointerId = null;
        Vector2? picked = null;
        Vector2 holeCursor = new(width / 2f, height / 2f);
        bool showHoleCursor = false;
        PrintableStlViewport.TopRuler rulerSelection = default;
        Vector2 rulerCursor = new(width / 2f, height / 2f);
        bool showRulerCursor = false;
        PrintableStlViewport.AxisView? axisView = null;
        PrintableStlViewport.AxisView? rulerPlane = null;
        bool IsTopView() => axisView is null && yaw.Value == 0 && pitch.Value == 0;
        bool CanMeasureProjection() => axisView.HasValue || IsTopView();
        Vector2 pan = default;
        bool movingPointer = false;
        bool changingView = false;
        Windows.Foundation.Point previous = default;
        yaw.ValueChanged += (_, _) => RotationChanged();
        pitch.ValueChanged += (_, _) => RotationChanged();
        zoom.ValueChanged += (_, _) => Invalidate();
        reset.Click += (_, _) => SetView(35, 55);
        top.Click += (_, _) => SetView(0, 0,
            resetFraming: ruler.IsChecked != true || axisView != PrintableStlViewport.AxisView.Bottom);
        front.Click += (_, _) => SetView(0, -89, resetFraming: false, axis: PrintableStlViewport.AxisView.Front);
        rear.Click += (_, _) => SetView(180, -89, resetFraming: false, axis: PrintableStlViewport.AxisView.Rear);
        side.Click += (_, _) => SetView(-90, -89, resetFraming: false, axis: PrintableStlViewport.AxisView.Side);
        oppositeSide.Click += (_, _) => SetView(90, -89, resetFraming: false, axis: PrintableStlViewport.AxisView.OppositeSide);
        bottom.Click += (_, _) => SetView(0, -89, resetFraming: false, axis: PrintableStlViewport.AxisView.Bottom);
        pick.Checked += (_, _) =>
        {
            move.IsChecked = false;
            SetView(0, 0, resetFraming: false);
            dialog.IsPrimaryButtonEnabled = false;
            selection.Visibility = Visibility.Visible;
            holeCursor = PrintableStlViewport.MoveRulerCursor(width, height,
                scene.ProjectTop(width, height, (float)zoom.Value, default, pan), default);
            holeCursorButton.Visibility = Visibility.Visible;
            holeCursorButton.IsEnabled = true;
            selection.Text = T("Pick a projected center in top view.", "Scegli un centro proiettato nella vista dall’alto.");
        };
        pick.Unchecked += (_, _) =>
        {
            picked = null;
            showHoleCursor = false;
            holeCursorButton.Visibility = Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = canEdit;
            selection.Visibility = Visibility.Collapsed;
            Invalidate();
        };
        holeCursorButton.GotFocus += (_, _) =>
        {
            showHoleCursor = true;
            Invalidate();
        };
        holeCursorButton.LostFocus += (_, _) =>
        {
            showHoleCursor = false;
            Invalidate();
        };
        bool OwnsPlainViewportKey(Control control, KeyRoutedEventArgs e)
        {
            if (e.Handled || closed || pointerId.HasValue || !scope.OwnsDialog(dialog) || !image.IsLoaded
                || image.Visibility != Visibility.Visible || !ReferenceEquals(image.XamlRoot, scope.Root)
                || !control.IsLoaded || !control.IsEnabled || control.Visibility != Visibility.Visible
                || !ReferenceEquals(control.XamlRoot, scope.Root)
                || !ReferenceEquals(FocusManager.GetFocusedElement(scope.Root), control)) return false;

            bool attached = false;
            for (DependencyObject? node = control; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: not Visibility.Visible }) return false;
                if (ReferenceEquals(node, dialog.Content)) { attached = true; break; }
            }
            if (!attached) return false;

            static bool Down(Windows.System.VirtualKey key) =>
                (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                    & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            return !Down(Windows.System.VirtualKey.Control) && !Down(Windows.System.VirtualKey.Shift)
                && !Down(Windows.System.VirtualKey.Menu) && !Down(Windows.System.VirtualKey.LeftWindows)
                && !Down(Windows.System.VirtualKey.RightWindows);
        }

        holeCursorButton.PreviewKeyDown += (_, e) =>
        {
            if (!OwnsPlainViewportKey(holeCursorButton, e) || !CanPickHoleCenter()) return;
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                if (!e.KeyStatus.WasKeyDown) PlaceHoleCenter(holeCursor.X, holeCursor.Y);
                e.Handled = true;
                return;
            }
            if (!LocalMeshPanKeys.TryDelta(e.Key, out Vector2 delta)) return;
            holeCursor = PrintableStlViewport.MoveRulerCursor(width, height, holeCursor, delta / 4);
            Invalidate();
            e.Handled = true;
        };
        holeCursorButton.Click += (_, _) => PlaceHoleCenter(holeCursor.X, holeCursor.Y);
        ruler.Checked += (_, _) =>
        {
            pick.IsChecked = false;
            pick.IsEnabled = false;
            move.IsChecked = false;
            if (!CanMeasureProjection()) SetView(0, 0, resetFraming: false);
            rulerPlane = axisView;
            CenterRulerCursor();
            rulerCursorButton.Visibility = Visibility.Visible;
            undoRulerPoint.Visibility = Visibility.Visible;
            flipRulerView.Visibility = Visibility.Visible;
            rulerCursorButton.IsEnabled = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;
            measurement.Visibility = Visibility.Visible;
            ShowMeasurement();
        };
        ruler.Unchecked += (_, _) =>
        {
            rulerSelection = default;
            showRulerCursor = false;
            rulerCursorButton.Visibility = Visibility.Collapsed;
            undoRulerPoint.Visibility = Visibility.Collapsed;
            flipRulerView.Visibility = Visibility.Collapsed;
            flipRulerView.IsEnabled = false;
            undoRulerPoint.IsEnabled = false;
            measurement.Visibility = Visibility.Collapsed;
            pick.IsEnabled = canEdit;
            dialog.IsPrimaryButtonEnabled = canEdit && (pick.IsChecked != true || picked.HasValue);
            dialog.IsSecondaryButtonEnabled = canEdit;
            Invalidate();
        };
        rulerCursorButton.GotFocus += (_, _) =>
        {
            showRulerCursor = true;
            Invalidate();
        };
        rulerCursorButton.LostFocus += (_, _) =>
        {
            showRulerCursor = false;
            Invalidate();
        };
        rulerCursorButton.PreviewKeyDown += (_, e) =>
        {
            if (!OwnsPlainViewportKey(rulerCursorButton, e) || !CanSelectRulerPoint()) return;
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                // Do not invoke the dialog's default Close action or add repeat points.
                if (!e.KeyStatus.WasKeyDown) PlaceRulerPoint(rulerCursor.X, rulerCursor.Y);
                e.Handled = true;
                return;
            }
            if (e.Key == Windows.System.VirtualKey.Home)
            {
                CenterRulerCursor();
                Invalidate();
                e.Handled = true;
                return;
            }
            if (e.Key == Windows.System.VirtualKey.Back)
            {
                if (!e.KeyStatus.WasKeyDown) UndoRulerPoint();
                e.Handled = true;
                return;
            }
            if (!LocalMeshPanKeys.TryDelta(e.Key, out Vector2 delta)) return;
            rulerCursor = PrintableStlViewport.MoveRulerCursor(width, height, rulerCursor, delta / 4);
            Invalidate();
            e.Handled = true;
        };
        rulerCursorButton.Click += (_, _) => PlaceRulerPoint(rulerCursor.X, rulerCursor.Y);
        undoRulerPoint.Click += (_, _) => UndoRulerPoint();
        flipRulerView.Click += (_, _) =>
        {
            if (closed || !CanSelectRulerPoint()
                || !PrintableStlViewport.TryOppositeOrthographic(axisView, out var opposite)) return;
            double horizontal = opposite switch
            {
                PrintableStlViewport.AxisView.Rear => 180,
                PrintableStlViewport.AxisView.Side => -90,
                PrintableStlViewport.AxisView.OppositeSide => 90,
                _ => 0
            };
            SetView(horizontal, opposite.HasValue ? -89 : 0, resetFraming: false, axis: opposite);
        };
        move.Checked += (_, _) =>
        {
            holeCursorButton.IsEnabled = false;
            rulerCursorButton.IsEnabled = false;
            undoRulerPoint.IsEnabled = false;
            flipRulerView.IsEnabled = false;
            if (pick.IsChecked == true)
                selection.Text = T("Turn off Move view to pick a hole center.", "Disattiva Sposta vista per scegliere il centro del foro.");
            if (ruler.IsChecked == true)
                measurement.Text = T("Turn off Move view to select measurement points.", "Disattiva Sposta vista per scegliere i punti della misura.");
        };
        move.Unchecked += (_, _) =>
        {
            holeCursorButton.IsEnabled = pick.IsChecked == true;
            rulerCursorButton.IsEnabled = ruler.IsChecked == true;
            if (pick.IsChecked == true)
                selection.Text = picked is { } position
                    ? FormattableString.Invariant($"X={position.X:0.#} · Y={position.Y:0.#} mm")
                    : T("Click inside the model in top view.", "Tocca il modello nella vista dall’alto.");
            if (ruler.IsChecked == true) ShowMeasurement();
        };
        move.PreviewKeyDown += (_, e) =>
        {
            if (!OwnsPlainViewportKey(move, e) || move.IsChecked != true
                || !LocalMeshPanKeys.TryDelta(e.Key, out Vector2 delta)) return;
            MoveView(delta);
            e.Handled = true;
        };
        bool OwnsPointerInput() => !closed && image.IsLoaded && scope.IsCurrent();
        image.PointerPressed += (_, e) =>
        {
            if (e.Handled || pointerId.HasValue || !OwnsPointerInput()) return;
            if (move.IsChecked != true && ruler.IsChecked == true && CanMeasureProjection())
            {
                var point = e.GetCurrentPoint(image).Position;
                PlaceRulerPoint(point.X, point.Y);
                e.Handled = true;
                return;
            }
            if (CanPickHoleCenter())
            {
                var point = e.GetCurrentPoint(image).Position;
                PlaceHoleCenter(point.X, point.Y);
                e.Handled = true;
                return;
            }
            if (!image.CapturePointer(e.Pointer)) return;
            movingPointer = move.IsChecked == true;
            pointerId = e.Pointer.PointerId;
            previous = e.GetCurrentPoint(image).Position;
            e.Handled = true;
        };
        image.PointerMoved += (_, e) =>
        {
            if (pointerId != e.Pointer.PointerId) return;
            if (!OwnsPointerInput())
            {
                EndDrag(image, e);
                return;
            }
            if (e.Handled) return;
            var point = e.GetCurrentPoint(image).Position;
            if (movingPointer) MoveView(new((float)(point.X - previous.X), (float)(point.Y - previous.Y)));
            else if (point.X != previous.X || point.Y != previous.Y)
            {
                axisView = null;
                yaw.Value = NormalizeYaw(yaw.Value + (point.X - previous.X) * 0.5);
                pitch.Value = Math.Clamp(pitch.Value - (point.Y - previous.Y) * 0.5, pitch.Minimum, pitch.Maximum);
                ApplyOrientation();
            }
            previous = point;
            e.Handled = true;
        };
        image.PointerWheelChanged += (_, e) =>
        {
            // Keep the frame stable during a drag and leave retired input to its owner.
            if (e.Handled || pointerId.HasValue || !OwnsPointerInput()) return;
            var pointer = e.GetCurrentPoint(image);
            int delta = pointer.Properties.MouseWheelDelta;
            if (pointer.Properties.IsHorizontalMouseWheel || delta == 0) return;
            double previousZoom = zoom.Value;
            zoom.Value = PrintableStlViewport.ZoomForVerticalWheel(previousZoom, zoom.Minimum, zoom.Maximum, delta);
            // Let the surrounding view scroll when the viewport did not zoom.
            if (zoom.Value == previousZoom) return;
            pan = PrintableStlViewport.PanForAnchoredZoom(width, height, pan,
                new((float)pointer.Position.X, (float)pointer.Position.Y), (float)previousZoom, (float)zoom.Value);
            e.Handled = true;
        };
        image.PointerReleased += EndDrag;
        image.PointerCanceled += EndDrag;
        image.PointerCaptureLost += EndDrag;

        PrintableStlViewport.RevisionReviewSelection? reviewed = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            reviewed = CaptureRevisionReview(hole: true);
            if (reviewed is null) args.Cancel = true;
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            reviewed = CaptureRevisionReview(hole: false);
            if (reviewed is null) args.Cancel = true;
        };
        PrintableStlViewport.RevisionReviewSelection? CaptureRevisionReview(bool hole) =>
            PrintableStlViewport.RevisionReviewSelection.Capture(hole, !closed && scope.IsCurrent(), canEdit,
                ruler.IsChecked == true, pick.IsChecked == true, IsTopView(), picked);

        Draw();
        ContentDialogResult choice;
        try { choice = await scope.ShowAsync(dialog); }
        catch (OperationCanceledException) when (scope.Token.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("The preview could not be opened.", "Impossibile aprire l’anteprima."));
            return;
        }
        finally { closed = true; }

        // Confirm only the option and projected center captured by the
        // actual button event, never later changes to the preview controls.
        if (!scope.IsCurrent() || ruler.IsChecked == true) return;
        if (reviewed is not { } exact) return;
        if (choice == ContentDialogResult.Primary && exact.Hole)
        {
            string? instruction = exact.PickedCenter is { } point
                ? T(FormattableString.Invariant($"Add a 5 mm through hole at X={point.X:0.#} Y={point.Y:0.#} mm"),
                    FormattableString.Invariant($"Aggiungi un foro passante da 5 mm a X={point.X:0.#} Y={point.Y:0.#} mm"))
                : null;
            await ShowPrintableRevisionAsync(scope, hole: true, initialInstruction: instruction);
        }
        else if (choice == ContentDialogResult.Secondary && !exact.Hole) await ShowPrintableRevisionAsync(scope, hole: false);

        void Draw()
        {
            if (axisView is { } axis)
                scene.RenderAxisInto(axis, frame, width, height, (float)zoom.Value, pan);
            else
                scene.RenderInto(frame, width, height, (float)yaw.Value, (float)pitch.Value, (float)zoom.Value, pan);
            if (picked is { } position && IsTopView())
            {
                Vector2 pixel = scene.ProjectTop(width, height, (float)zoom.Value, position, pan);
                int x = (int)MathF.Round(pixel.X), y = (int)MathF.Round(pixel.Y);
                for (int d = -6; d <= 6; d++) { Mark(x + d, y); Mark(x, y + d); }
            }
            if (showHoleCursor && CanPickHoleCenter())
            {
                int x = (int)holeCursor.X, y = (int)holeCursor.Y;
                for (int d = 3; d <= 9; d++)
                {
                    Mark(x + d, y, cursor: true);
                    Mark(x - d, y, cursor: true);
                    Mark(x, y + d, cursor: true);
                    Mark(x, y - d, cursor: true);
                }
            }
            if (ruler.IsChecked == true && CanMeasureProjection())
            {
                scene.DrawRulerGuideInto(rulerSelection, frame, width, height, (float)zoom.Value, pan);
                DrawRulerPoint(rulerSelection.First);
                DrawRulerPoint(rulerSelection.Second);
                if (showRulerCursor && move.IsChecked != true)
                {
                    int x = (int)rulerCursor.X, y = (int)rulerCursor.Y;
                    for (int d = 3; d <= 9; d++)
                    {
                        Mark(x + d, y, cursor: true);
                        Mark(x - d, y, cursor: true);
                        Mark(x, y + d, cursor: true);
                        Mark(x, y - d, cursor: true);
                    }
                }
            }
            using Stream pixels = bitmap.PixelBuffer.AsStream();
            pixels.Write(frame, 0, frame.Length);
            bitmap.Invalidate();
        }

        void DrawRulerPoint((double X, double Y)? point)
        {
            if (point is not { } p) return;
            Vector2 pixel = scene.ProjectOrthographic(width, height, (float)zoom.Value, new((float)p.X, (float)p.Y), pan);
            int x = (int)MathF.Round(pixel.X), y = (int)MathF.Round(pixel.Y);
            for (int d = -6; d <= 6; d++) { Mark(x + d, y); Mark(x, y + d); }
        }

        bool CanSelectRulerPoint() => move.IsChecked != true && ruler.IsChecked == true
            && CanMeasureProjection() && scope.IsCurrent();

        void CenterRulerCursor() => rulerCursor = PrintableStlViewport.MoveRulerCursor(width, height,
            scene.ProjectOrthographic(width, height, (float)zoom.Value, default, pan), default);

        void PlaceRulerPoint(double x, double y)
        {
            if (!CanSelectRulerPoint()) return;
            if (scene.PickOrthographicProjected(axisView, width, height, (float)zoom.Value, x, y, pan, includeRasterEdge: true) is not { } location)
            {
                measurement.Text = T("Choose a point inside the model’s projected bounds.",
                    "Scegli un punto dentro i limiti della proiezione del modello.");
                return;
            }
            rulerSelection = rulerSelection.Add(location);
            ShowMeasurement();
            Invalidate();
        }

        void UndoRulerPoint()
        {
            if (!CanSelectRulerPoint() || rulerSelection.First is null) return;
            rulerSelection = rulerSelection.UndoLast();
            ShowMeasurement();
            Invalidate();
        }

        void ShowMeasurement()
        {
            bool canSelect = CanSelectRulerPoint();
            undoRulerPoint.IsEnabled = canSelect && rulerSelection.First is not null;
            flipRulerView.IsEnabled = canSelect;
            string axes = axisView switch
            {
                PrintableStlViewport.AxisView.Front or PrintableStlViewport.AxisView.Rear => "XZ",
                PrintableStlViewport.AxisView.Side or PrintableStlViewport.AxisView.OppositeSide => "YZ",
                _ => "XY"
            };
            string label = T($"Projected {axes} only, not a surface measurement.",
                $"Solo proiezione {axes}, non una misura sulla superficie.");
            if (rulerSelection.Measure() is { } measure)
            {
                string dimensions = FormattableString.Invariant(
                    $"≈ {measure.Distance:0.0} mm · |Δ{axes[0]}| {measure.XSpan:0.0} mm · |Δ{axes[1]}| {measure.YSpan:0.0} mm");
                if (rulerSelection.ProjectedInclinationDegrees() is { } angle)
                {
                    string degrees = FormattableString.Invariant($"≈ {angle:0.0}°");
                    dimensions += "\n" + T($"Projected angle to horizontal {axes[0]} axis: {degrees}",
                        $"Angolo proiettato rispetto all’asse orizzontale {axes[0]}: {degrees}");
                }
                measurement.Text = dimensions + "\n" + label + " "
                    + T("The dashed guide joins the selected points. Select another first point to measure again.",
                        "La linea tratteggiata unisce i punti selezionati. Scegli un nuovo primo punto per misurare ancora.");
            }
            else
                measurement.Text = (rulerSelection.First is null
                    ? T("Select the first point.", "Scegli il primo punto.")
                    : T("Select the second point.", "Scegli il secondo punto.")) + " " + label;
        }

        void Mark(int x, int y, bool cursor = false)
        {
            if ((uint)x >= width || (uint)y >= height) return;
            int i = (y * width + x) * 4;
            frame[i] = cursor ? (byte)255 : (byte)45; frame[i + 1] = cursor ? (byte)230 : (byte)140; frame[i + 2] = 255;
        }

        bool CanPickHoleCenter() =>
            !closed && scope.IsCurrent() && canEdit && pick.IsChecked == true && IsTopView() &&
            ruler.IsChecked != true && move.IsChecked != true;

        void PlaceHoleCenter(double pixelX, double pixelY)
        {
            if (!CanPickHoleCenter()) return;
            picked = scene.PickTop(width, height, (float)zoom.Value, pixelX, pixelY, pan);
            dialog.IsPrimaryButtonEnabled = picked.HasValue;
            selection.Text = picked is { } position
                ? FormattableString.Invariant($"X={position.X:0.#} · Y={position.Y:0.#} mm")
                : T("Pick a position inside the model bounds.", "Scegli un punto dentro i limiti del modello.");
            Invalidate();
        }

        void RotationChanged()
        {
            if (changingView) return;
            axisView = null;
            ApplyOrientation();
        }

        void ApplyOrientation()
        {
            if (!IsTopView() && pick.IsChecked == true) pick.IsChecked = false;
            if (ruler.IsChecked == true)
            {
                if (!CanMeasureProjection()) ruler.IsChecked = false;
                else if (rulerPlane != axisView)
                {
                    if (PrintableStlViewport.TryReflectOrthographic(rulerPlane, axisView, out bool vertical))
                    {
                        rulerSelection = rulerSelection.Reflect(vertical);
                        (pan, rulerCursor) = PrintableStlViewport.ReflectRulerFraming(width, height, pan, rulerCursor, vertical);
                    }
                    else
                    {
                        rulerSelection = default;
                        CenterRulerCursor();
                    }
                    rulerPlane = axisView;
                    ShowMeasurement();
                }
            }
            Invalidate();
        }

        void Invalidate()
        {
            if (closed || pending || !scope.IsLive()) return;
            pending = true;
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                pending = false;
                if (!closed && scope.IsLive()) Draw();
            })) pending = false;
        }

        void MoveView(Vector2 delta)
        {
            pan = PrintableStlViewport.ClampPan(width, height, pan + delta);
            Invalidate();
        }

        void SetView(double horizontal, double vertical, bool resetFraming = true,
            PrintableStlViewport.AxisView? axis = null)
        {
            changingView = true;
            try
            {
                axisView = axis;
                yaw.Value = horizontal;
                pitch.Value = vertical;
                if (resetFraming) { zoom.Value = 1; pan = default; }
            }
            finally { changingView = false; }
            ApplyOrientation();
        }

        void EndDrag(object sender, PointerRoutedEventArgs e)
        {
            if (pointerId != e.Pointer.PointerId) return;
            pointerId = null;
            image.ReleasePointerCapture(e.Pointer);
        }

        static double NormalizeYaw(double value) => ((value + 180) % 360 + 360) % 360 - 180;
        static Slider SliderFor(string id, string name, double minimum, double maximum, double value, double step)
        {
            var slider = new Slider { Header = name, Minimum = minimum, Maximum = maximum, Value = value, StepFrequency = step };
            AutomationProperties.SetAutomationId(slider, id);
            return slider;
        }
    }

    private PrintableRevisionScope? TryCapturePrintableRevision(ChatMessage message)
    {
        if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root || GamingManager.Current.IsActive) return null;
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        if (session.IsBusy || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)) return null;
        ChatAttachment? source = message.Attachments.SingleOrDefault(a => a?.MediaType == "model/stl");
        return source == null ? null : new(this, root, session, owner, message, source);
    }

    /// <summary>One nonrenewable owner for both the viewport and its eventual confirmation.</summary>
    private sealed class PrintableRevisionScope : IDisposable
    {
        private readonly ChatView _view;
        private readonly ChatAttachment _source;
        private readonly string? _recipe;
        private readonly string? _messageId;
        private readonly GamingManager _gaming;
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly long _visibilityCallback;
        private ContentDialog? _showing;

        internal XamlRoot Root { get; }
        internal ChatSession Session { get; }
        internal Conversation Owner { get; }
        internal ChatMessage Message { get; }
        internal string SourcePath { get; }
        internal string? SourceReceipt { get; }
        internal CancellationToken Token { get; }

        internal PrintableRevisionScope(ChatView view, XamlRoot root, ChatSession session, Conversation owner,
            ChatMessage message, ChatAttachment source)
        {
            _view = view; Root = root; Session = session; Owner = owner; Message = message; _source = source;
            SourcePath = source.LocalPath;
            SourceReceipt = message.PrintableStlSha256;
            _recipe = message.PrintableRecipeJson;
            _messageId = message.MessageId;
            _gaming = GamingManager.Current;
            _dispatcher = view.DispatcherQueue;
            Token = _lifetime.Token;
            session.ConversationChanged += Revoke;
            view.Unloaded += OnUnloaded;
            _visibilityCallback = view.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                // Workspace navigation collapses the cached Chat without unloading it.
                if (view.Visibility != Visibility.Visible) Revoke();
            });
            _gaming.StateChanged += OnGamingChanged;
        }

        internal bool IsLive() => !Token.IsCancellationRequested && _view.IsLoaded
            && _view.Visibility == Visibility.Visible && ReferenceEquals(_view.XamlRoot, Root)
            && !Session.IsBusy && ReferenceEquals(Session.Conversation, Owner);

        internal bool IsCurrent() => IsLive() && !_gaming.IsActive
            && ChatPrintableRevisionPolicy.IsSelectable(Owner, Message)
            // The session may assign a missing legacy ID when creating the bound request.
            && (string.IsNullOrEmpty(_messageId) || string.Equals(_messageId, Message.MessageId, StringComparison.Ordinal))
            && ReferenceEquals(_source, Message.Attachments.SingleOrDefault(a => a?.MediaType == "model/stl"))
            && string.Equals(SourcePath, _source.LocalPath, StringComparison.Ordinal)
            && string.Equals(SourceReceipt, Message.PrintableStlSha256, StringComparison.Ordinal)
            && string.Equals(_recipe, Message.PrintableRecipeJson, StringComparison.Ordinal);

        internal bool OwnsDialog(ContentDialog dialog) => ReferenceEquals(_showing, dialog) && IsCurrent();

        internal async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
        {
            if (!IsCurrent()) return ContentDialogResult.None;
            dialog.PrimaryButtonClick += (_, args) => { if (!IsCurrent()) args.Cancel = true; };
            dialog.SecondaryButtonClick += (_, args) => { if (!IsCurrent()) args.Cancel = true; };
            _showing = dialog;
            try { return await dialog.ShowAsync(); }
            finally { _showing = null; }
        }

        private void Revoke()
        {
            try { _lifetime.Cancel(); }
            catch (ObjectDisposedException) { return; }
            _dispatcher.TryEnqueue(() =>
            {
                try { _showing?.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }

        private void OnUnloaded(object sender, RoutedEventArgs args) => Revoke();
        private void OnGamingChanged(object? sender, EventArgs args) { if (_gaming.IsActive) Revoke(); }

        public void Dispose()
        {
            _showing = null;
            Session.ConversationChanged -= Revoke;
            _view.Unloaded -= OnUnloaded;
            _view.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallback);
            _gaming.StateChanged -= OnGamingChanged;
            _lifetime.Dispose();
        }
    }

    private static Expander BuildPrintableVolumeReview(PrintableStlViewport scene, Func<bool> ownsView)
    {
        var panel = new StackPanel { Spacing = 6 };
        var width = Dimension(T("Usable width X (mm)", "Larghezza utile X (mm)"), "Chat_Printable_VolumeWidth");
        var depth = Dimension(T("Usable depth Y (mm)", "Profondità utile Y (mm)"), "Chat_Printable_VolumeDepth");
        var height = Dimension(T("Usable height Z (mm)", "Altezza utile Z (mm)"), "Chat_Printable_VolumeHeight");
        var compare = new Button { Content = T("Compare dimensions", "Confronta le dimensioni") };
        AutomationProperties.SetAutomationId(compare, "Chat_Printable_CompareVolume");
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(result, "Chat_Printable_VolumeResult");
        width.TextChanged += ClearResult;
        depth.TextChanged += ClearResult;
        height.TextChanged += ClearResult;
        compare.Click += (_, _) =>
        {
            if (!ownsView()) return;
            var review = scene.ReviewBuildVolume(width.Text, depth.Text, height.Text);
            string summary = review?.Fit switch
            {
                PrintableBuildVolumeFit.CurrentAxes => T("The mesh dimensions fit along the current axes.",
                    "Le dimensioni della mesh rientrano sugli assi attuali."),
                PrintableBuildVolumeFit.QuarterTurnOnBed => T("The mesh dimensions fit only after a 90° turn around Z, among the two orientations checked. No rotation was applied.",
                    "Tra i due orientamenti verificati, le dimensioni rientrano solo ruotando di 90° attorno a Z. Non è stata applicata alcuna rotazione."),
                PrintableBuildVolumeFit.ExceedsVolume => T("The mesh dimensions exceed the entered volume in both orientations checked.",
                    "Le dimensioni della mesh superano il volume indicato in entrambi gli orientamenti verificati."),
                _ => T("Enter three positive dimensions up to 10,000 mm, with at most two decimal digits.",
                    "Inserisci tre dimensioni positive fino a 10.000 mm, con al massimo due cifre decimali.")
            };
            if (review is { } margins)
            {
                bool italian = T("en", "it") == "it";
                string Axes(PrintableStlViewport.AxisClearance clearance) =>
                    $"X {PrintableStlViewport.AxisClearance.Describe(clearance.X, italian)} · "
                    + $"Y {PrintableStlViewport.AxisClearance.Describe(clearance.Y, italian)} · "
                    + $"Z {PrintableStlViewport.AxisClearance.Describe(clearance.Z, italian)}";
                summary += "\n" + T("Bounds difference in mm (+ spare, − over), rounded for display:",
                    "Differenza d’ingombro in mm (+ margine, − eccedenza), arrotondata per la visualizzazione:")
                    + "\n" + T("Current: ", "Attuale: ") + Axes(margins.Current)
                    + "\n" + T("90° around Z: ", "90° attorno a Z: ") + Axes(margins.QuarterTurn);
            }
            if (ownsView()) result.Text = summary;
        };
        panel.Children.Add(new TextBlock
        {
            Text = T("Bounds only: excludes brims, supports and reserved margins. This does not verify printability.",
                "Solo ingombro: non considera brim, supporti e margini riservati. Non verifica la stampabilità."),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(width);
        panel.Children.Add(depth);
        panel.Children.Add(height);
        panel.Children.Add(compare);
        panel.Children.Add(result);
        var expander = new Expander { Header = T("Check build volume", "Verifica il volume di stampa"), Content = panel };
        AutomationProperties.SetAutomationId(expander, "Chat_Printable_BuildVolume");
        return expander;

        void ClearResult(object sender, TextChangedEventArgs args) => result.Text = string.Empty;

        static TextBox Dimension(string label, string id)
        {
            var box = new TextBox { Header = label };
            AutomationProperties.SetAutomationId(box, id);
            return box;
        }
    }

    private static StackPanel BuildPrintableGapReview(PrintableStlViewport scene, byte[] heldBytes,
        Func<bool> ownsView, CancellationToken ct)
    {
        var panel = new StackPanel { Spacing = 6 };
        var height = new TextBox
        {
            Header = T("Height above mesh base (mm)", "Quota sopra la base della mesh (mm)"),
            MaxLength = 12
        };
        AutomationProperties.SetAutomationId(height, "Chat_Printable_GapHeight");
        var upper = new TextBox
        {
            Header = T("Second height for comparison (optional, mm)", "Seconda quota da confrontare (opzionale, mm)"),
            MaxLength = 12
        };
        AutomationProperties.SetAutomationId(upper, "Chat_Printable_GapUpperHeight");
        var axis = new ComboBox
        {
            Header = T("Measurement direction", "Direzione di misura"),
            ItemsSource = new[] { T("Along X", "Lungo X"), T("Along Y", "Lungo Y") },
            SelectedIndex = 0
        };
        AutomationProperties.SetAutomationId(axis, "Chat_Printable_GapAxis");
        var offsetX = new TextBox { Header = T("X offset from center (optional, mm)", "Spostamento X dal centro (opzionale, mm)"), MaxLength = 12 };
        var offsetY = new TextBox { Header = T("Y offset from center (optional, mm)", "Spostamento Y dal centro (opzionale, mm)"), MaxLength = 12 };
        AutomationProperties.SetAutomationId(offsetX, "Chat_Printable_GapOffsetX");
        AutomationProperties.SetAutomationId(offsetY, "Chat_Printable_GapOffsetY");
        var measure = new Button { Content = T("Measure inner gap", "Misura il varco interno") };
        AutomationProperties.SetAutomationId(measure, "Chat_Printable_MeasureInnerGap");
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(result, "Chat_Printable_InnerGapResult");
        AutomationProperties.SetLiveSetting(result, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        panel.Children.Add(new TextBlock
        {
            Text = T("Leave X and Y blank for a centered check, or enter offsets from the mesh bounds center to place a point inside the opening. This measures one line, not a diameter, fit or printability.",
                "Lascia X e Y vuoti per misurare al centro oppure indica gli spostamenti dal centro della mesh per posizionare un punto nel varco. Misura una sola linea, non il diametro, la compatibilità o la stampabilità."),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(height);
        panel.Children.Add(upper);
        panel.Children.Add(axis);
        panel.Children.Add(offsetX);
        panel.Children.Add(offsetY);
        panel.Children.Add(measure);
        panel.Children.Add(result);
        int inputRevision = 0;
        void RetireMeasurement() { inputRevision++; result.Text = string.Empty; }
        height.TextChanged += (_, _) => RetireMeasurement();
        upper.TextChanged += (_, _) => RetireMeasurement();
        offsetX.TextChanged += (_, _) => RetireMeasurement();
        offsetY.TextChanged += (_, _) => RetireMeasurement();
        axis.SelectionChanged += (_, _) => RetireMeasurement();
        measure.Click += async (_, _) =>
        {
            if (!ownsView() || ct.IsCancellationRequested || !measure.IsEnabled) return;
            string entry = height.Text.Trim();
            const NumberStyles style = NumberStyles.AllowDecimalPoint;
            if (!(double.TryParse(entry, style, CultureInfo.CurrentCulture, out double z)
                    || double.TryParse(entry, style, CultureInfo.InvariantCulture, out z))
                || !double.IsFinite(z) || z <= 0 || z >= scene.SizeMm.Z)
            {
                result.Text = T("Enter a height in mm strictly above the base and below the top.",
                    "Inserisci una quota in mm sopra la base e sotto la sommità.");
                return;
            }
            double? upperHeight = null;
            string upperEntry = upper.Text.Trim();
            if (upperEntry.Length != 0)
            {
                if (!(double.TryParse(upperEntry, style, CultureInfo.CurrentCulture, out double end)
                        || double.TryParse(upperEntry, style, CultureInfo.InvariantCulture, out end))
                    || !(z < end && end < scene.SizeMm.Z))
                {
                    result.Text = T("The second height must be higher than the first and below the mesh top.",
                        "La seconda quota deve essere sopra la prima e sotto la sommità della mesh.");
                    return;
                }
                upperHeight = end;
            }
            if (axis.SelectedIndex is not (0 or 1)) return;
            var direction = axis.SelectedIndex == 0 ? PrintableGapAxis.X : PrintableGapAxis.Y;
            string gapAxis = direction == PrintableGapAxis.X ? "X" : "Y";
            string fixedAxis = direction == PrintableGapAxis.X ? "Y" : "X";
            string xText = offsetX.Text.Trim(), yText = offsetY.Text.Trim();
            bool selected = xText.Length != 0 || yText.Length != 0;
            if (!TryOffset(xText, out double x) || !TryOffset(yText, out double y))
            {
                result.Text = T("Enter a numeric X and Y offset in mm, or leave either blank for zero.",
                    "Inserisci uno spostamento numerico X e Y in mm o lascia vuoto il campo per zero.");
                return;
            }
            int revision = inputRevision;
            measure.IsEnabled = false;
            result.Text = T("Checking the opened mesh snapshot…", "Controllo dell’istantanea della mesh aperta…");
            try
            {
                string position = selected
                    ? T($"X offset {x:G}, Y offset {y:G} mm", $"spostamento X {x:G}, Y {y:G} mm")
                    : T($"{fixedAxis} center", $"centro {fixedAxis}");
                if (upperHeight is double endHeight)
                {
                    var profile = await Task.Run(() => scene.MeasureGapProfile(heldBytes, z, endHeight, direction,
                        selected ? (x, y) : null, ct), ct);
                    if (!ownsView() || ct.IsCancellationRequested || revision != inputRevision) return;
                    result.Text = profile is { } samples
                        ? T($"Three {gapAxis} gap samples ({position}):", $"Tre misure del varco in {gapAxis} ({position}):")
                            + "\n" + Describe(samples.Lower) + "\n" + Describe(samples.Middle) + "\n" + Describe(samples.Upper)
                            + "\n" + T("Samples only; they do not prove a continuous opening, diameter or fit.",
                                "Sono misure puntuali: non dimostrano un passaggio continuo, il diametro o la compatibilità.")
                        : T("No sectional comparison was available.", "Non è disponibile un confronto delle sezioni.");
                    return;
                }
                var width = await Task.Run(() => selected
                    ? scene.MeasureGapAtPoint(heldBytes, z, direction, x, y, ct)
                    : scene.MeasureCenteredGap(heldBytes, z, direction, ct), ct);
                if (!ownsView() || ct.IsCancellationRequested || revision != inputRevision) return;
                result.Text = width is double gap
                    ? T($"Inner {gapAxis} gap: ≈ {gap:0.00} mm at {z:G} mm above the base ({position}).",
                        $"Varco interno in {gapAxis}: ≈ {gap:0.00} mm a {z:G} mm sopra la base ({position}).")
                    : T("No unambiguous inner gap contains that point. Try another height or offset.",
                        "Il punto non appartiene a un varco interno non ambiguo. Prova un’altra quota o spostamento.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                if (ownsView()) measure.IsEnabled = true;
            }
        };
        static string Describe(PrintableGapSection sample) => FormattableString.Invariant($"{sample.HeightMm:G6} mm: ")
            + (sample.GapMm is double gap
                ? FormattableString.Invariant($"≈ {gap:0.00} mm")
                : T("No unambiguous opening", "Nessun varco non ambiguo"));
        static bool TryOffset(string text, out double value)
        {
            value = 0;
            if (text.Length == 0) return true;
            const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
            return (double.TryParse(text, style, CultureInfo.CurrentCulture, out value)
                    || double.TryParse(text, style, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value);
        }
        return panel;
    }

    private static (PrintableStlViewport Scene, string Sha256, PrintableTopologyObservation Topology,
        int? ClosedSurfaceShells, byte[]? GapSource) ReadGeneratedViewport(
        string localPath, string? expectedSha256, CancellationToken ct)
    {
        byte[] bytes = PrintableStlViewport.ReadGeneratedBytes(AppPaths.GeneratedModelsDir, localPath, ct);
        var scene = PrintableStlViewport.Read(bytes, ct);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        ct.ThrowIfCancellationRequested();
        var topology = PrintableStlViewport.ObserveTopology(bytes, expectedSha256, digest, out int? shells, ct);
        // Preserve only the exact, bounded snapshot used for the closed-shell
        // observation. A gap click never reopens a mutable path.
        return (scene, digest, topology, shells,
            topology == PrintableTopologyObservation.Closed && shells == 1 ? bytes : null);
    }
}
