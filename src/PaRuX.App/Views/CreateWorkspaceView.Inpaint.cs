using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Services;
using PaRuX.Contracts;
using Windows.Storage.Streams;

namespace PaRuX.Views
{
    /// <summary>
    /// "Mask inpaint" mode of Create > Image edit: the user paints (or erases) a mask over the loaded image with a brush
    /// of adjustable size, can invert or clear it, and the image plus mask go to PaRuX Core as an "inpaint" job. The mask
    /// itself lives in <see cref="InpaintMaskModel"/> and every rule and string in <see cref="CreateInpaintPresenter"/>;
    /// this file draws the canvas and forwards local editing input.
    /// </summary>
    public sealed partial class CreateWorkspaceView
    {
        private const double InpaintDisplayMax = 480;

        private readonly StackPanel _inpaintPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        private readonly Grid _inpaintCanvas = new Grid { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly StackPanel _inpaintStampHost = new() { Visibility = Visibility.Collapsed };
        private InpaintStampScope? _inpaintStampScope;
        private sealed record InpaintStampScope(InpaintSourceSnapshot Snapshot, InpaintMaskModel Mask,
            BitmapImage Image, long Visit, Button Apply);
        private readonly Image _inpaintSourceImage = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill, IsHitTestVisible = false };
        private readonly Image _inpaintOverlayImage = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill, Opacity = 0.55, IsHitTestVisible = false };
        private readonly Slider _inpaintBrush = new Slider { Minimum = 1, Maximum = 100, Value = 12, Width = 240 };
        private readonly TextBlock _inpaintBrushLabel = new TextBlock { FontSize = 12, Opacity = 0.75 };
        private readonly RadioButton _inpaintPaintTool = new RadioButton { Content = T("Paint", "Disegna"), GroupName = "CreateInpaintTool", IsChecked = true };
        private readonly RadioButton _inpaintEraseTool = new RadioButton { Content = T("Erase", "Cancella"), GroupName = "CreateInpaintTool" };
        private readonly NumberBox _inpaintGrow = new NumberBox { Minimum = 0, Maximum = 64, Value = 6, SmallChange = 2, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        private readonly TextBlock _inpaintCoverage = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        private readonly StackPanel _inpaintResultStrip = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
        private readonly Image _inpaintResultImage = new Image { MaxWidth = InpaintDisplayMax, MaxHeight = InpaintDisplayMax, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly Button _inpaintCompare = new()
        {
            Content = T("Show original", "Mostra originale"), Visibility = Visibility.Collapsed
        };
        private sealed record InpaintComparison(InpaintSourceSnapshot Snapshot, long Visit,
            BitmapImage Original, BitmapImage Result, string ResultCaption);
        private InpaintComparison? _inpaintComparison;
        private long _inpaintResultRequest;
        private readonly TextBlock _inpaintResultCaption = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        private InpaintMaskModel? _inpaintMask;
        private WriteableBitmap? _inpaintOverlay;
        private readonly Button _inpaintUndo = new() { Content = T("Undo mask change", "Annulla modifica maschera"), IsEnabled = false };
        private readonly Button _inpaintRedo = new() { Content = T("Redo mask change", "Ripristina modifica maschera"), IsEnabled = false };
        private uint _inpaintPointerId;
        private long _inpaintStrokeVisit;
        private bool _inpaintDrawing;
        private (double X, double Y)? _inpaintLast;

        private void BuildInpaintControls(StackPanel editPanel)
        {
            AutomationProperties.SetAutomationId(_inpaintPanel, CreateInpaintPresenter.Panel);
            AutomationProperties.SetAutomationId(_inpaintCanvas, CreateInpaintPresenter.Canvas);
            AutomationProperties.SetName(_inpaintCanvas, T("Mask canvas: paint over the area to replace", "Tela della maschera: dipingi sull'area da sostituire"));
            AutomationProperties.SetAutomationId(_inpaintBrush, CreateInpaintPresenter.BrushSlider);
            AutomationProperties.SetName(_inpaintBrush, T("Brush size", "Dimensione del pennello"));
            AutomationProperties.SetAutomationId(_inpaintPaintTool, CreateInpaintPresenter.PaintTool);
            AutomationProperties.SetAutomationId(_inpaintEraseTool, CreateInpaintPresenter.EraseTool);
            AutomationProperties.SetAutomationId(_inpaintGrow, CreateInpaintPresenter.GrowBox);
            AutomationProperties.SetName(_inpaintGrow, T("Edge blend in pixels", "Sfumatura dei bordi in pixel"));
            AutomationProperties.SetAutomationId(_inpaintCoverage, CreateInpaintPresenter.CoverageText);
            AutomationProperties.SetAutomationId(_inpaintResultStrip, CreateInpaintPresenter.ResultStrip);
            AutomationProperties.SetAutomationId(_inpaintResultImage, CreateInpaintPresenter.ResultImage);
            AutomationProperties.SetName(_inpaintResultImage, T("Inpainted result", "Risultato dell'inpainting"));

            _inpaintCanvas.Children.Add(_inpaintSourceImage);
            _inpaintCanvas.Children.Add(_inpaintOverlayImage);
            _inpaintCanvas.PointerPressed += OnInpaintPointerPressed;
            _inpaintCanvas.PointerMoved += OnInpaintPointerMoved;
            _inpaintCanvas.PointerReleased += OnInpaintPointerEnd;
            _inpaintCanvas.PointerCanceled += OnInpaintPointerEnd;
            _inpaintCanvas.PointerCaptureLost += OnInpaintPointerEnd;

            GuidanceUi.Help(_inpaintBrush, ControlHelpIds.MediaBrush);
            _inpaintBrush.ValueChanged += (_, _) => _inpaintBrushLabel.Text = CreateInpaintPresenter.BrushLabel(_inpaintBrush.Value);
            _inpaintBrushLabel.Text = CreateInpaintPresenter.BrushLabel(_inpaintBrush.Value);

            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            tools.Children.Add(_inpaintPaintTool);
            tools.Children.Add(_inpaintEraseTool);
            var invert = new Button { Content = T("Invert mask", "Inverti la maschera") };
            AutomationProperties.SetAutomationId(invert, CreateInpaintPresenter.InvertButton);
            invert.Click += (_, _) => ChangeInpaintMask(mask => mask.Invert());
            var clear = new Button { Content = T("Clear mask", "Cancella la maschera") };
            AutomationProperties.SetAutomationId(clear, CreateInpaintPresenter.ClearButton);
            clear.Click += (_, _) => ChangeInpaintMask(mask => mask.Clear());
            tools.Children.Add(invert);
            tools.Children.Add(clear);
            AutomationProperties.SetAutomationId(_inpaintUndo, "Create_Inpaint_Undo_Button");
            AutomationProperties.SetAutomationId(_inpaintRedo, "Create_Inpaint_Redo_Button");
            _inpaintUndo.Click += (_, _) => MoveInpaintMaskHistory(redo: false);
            _inpaintRedo.Click += (_, _) => MoveInpaintMaskHistory(redo: true);
            // Keep the extra controls off the brush row on narrower windows.
            var history = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            history.Children.Add(_inpaintUndo);
            history.Children.Add(_inpaintRedo);

            var brushRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            brushRow.Children.Add(_inpaintBrush);
            brushRow.Children.Add(_inpaintBrushLabel);

            _inpaintPanel.Children.Add(_inpaintCanvas);
            _inpaintPanel.Children.Add(tools);
            _inpaintPanel.Children.Add(history);
            _inpaintPanel.Children.Add(brushRow);
            _inpaintPanel.Children.Add(_inpaintStampHost);
            _inpaintPanel.Children.Add(Labeled("Edge blend (pixels)", _inpaintGrow, ControlHelpIds.MediaMaskBlend));
            _inpaintPanel.Children.Add(_inpaintCoverage);

            _inpaintResultStrip.Children.Add(new TextBlock { Text = T("Inpaint preview", "Anteprima ritocco"), FontSize = 12, Opacity = 0.68 });
            _inpaintResultStrip.Children.Add(_inpaintResultImage);
            _inpaintResultStrip.Children.Add(_inpaintResultCaption);
            AutomationProperties.SetAutomationId(_inpaintCompare, "Create_Inpaint_Compare_Button");
            _inpaintCompare.Click += (_, _) => ToggleInpaintComparison();
            _inpaintResultStrip.Children.Add(_inpaintCompare);

            editPanel.Children.Add(_inpaintPanel);
            editPanel.Children.Add(_inpaintResultStrip);
            RefreshInpaintCoverage();
        }

        private bool InpaintMode => SelectedEditType() == CreateInpaintPresenter.ModeTag;

        private void ApplyInpaintModeVisibility()
        {
            _inpaintPanel.Visibility = InpaintMode ? Visibility.Visible : Visibility.Collapsed;
            if (!InpaintMode)
            {
                FinishInpaintStroke();
                RetireInpaintComparison();
            }
            RefreshInpaintStampControls();
            RefreshInpaintCoverage();
        }

        private long _editVisit;
        private long _editSelection;
        private long _editPickerRequest;
        private InpaintSourceSnapshot? _inpaintReviewedSource;

        private bool OwnsEditVisit(long visit) => _editVisit == visit && _createLoaded && Visibility == Visibility.Visible
            && _selectedMode == "Edit" && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive();

        private bool OwnsInpaintSnapshot(InpaintSourceSnapshot snapshot, long visit) =>
            OwnsEditVisit(visit) && InpaintMode && ReferenceEquals(_inpaintReviewedSource, snapshot)
            && snapshot.Selection == _editSelection && snapshot.Path == _editSourcePath;

        private async Task ChooseEditSourceAsync()
        {
            long visit = _editVisit;
            if (!OwnsEditVisit(visit) || _operations.IsBusy) return;
            long request = ++_editPickerRequest;
            string? picked = await PickFileAsync([".png", ".jpg", ".jpeg", ".webp"]);
            if (string.IsNullOrWhiteSpace(picked) || _editPickerRequest != request || !OwnsEditVisit(visit) || _operations.IsBusy)
                return;
            await SelectEditSourceAsync(picked);
        }

        private async Task UseHandedOffEditSourceAsync(string path)
        {
            if (_operations.IsBusy || !_createLoaded || Visibility != Visibility.Visible
                || GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive()) return;
            SelectMode("Edit");
            if (OwnsEditVisit(_editVisit)) await SelectEditSourceAsync(path);
        }

        /// <summary>All source handoffs retire the old mask before an asynchronous read.</summary>
        private async Task SelectEditSourceAsync(string path)
        {
            long visit = _editVisit;
            long selection = ++_editSelection;
            ++_editPickerRequest;
            _editSourcePath = path;
            _editSourceLabel.Text = Path.GetFileName(path);
            _inpaintReviewedSource = null;
            RetireInpaintStampControls();
            _cutoutSourcePreview.Source = null;
            _cutoutSourcePreview.Visibility = Visibility.Collapsed;
            FinishInpaintStroke();
            _inpaintMask = null;
            _inpaintOverlay = null;
            _inpaintCanvas.Visibility = Visibility.Collapsed;
            _inpaintSourceImage.Source = null;
            _inpaintOverlayImage.Source = null;
            RetireInpaintComparison();
            _inpaintResultImage.Source = null;
            _inpaintResultStrip.Visibility = Visibility.Collapsed;
            RefreshInpaintCoverage();

            bool Current() => OwnsEditVisit(visit) && _editSelection == selection && _editSourcePath == path;
            try
            {
                byte[] bytes = await VideoStartImageUpload.ReadPickedFileAsync(path, CancellationToken.None);
                if (!Current()) return;
                var reviewed = InpaintSourceSnapshot.Capture(path, selection, bytes);
                if (reviewed is null) throw new InvalidDataException("Unsupported image header.");
                using var memory = new MemoryStream(bytes, writable: false);
                using IRandomAccessStream stream = memory.AsRandomAccessStream();
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                if (!Current()) return;
                int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
                if (width != reviewed.Width || height != reviewed.Height)
                    throw new InvalidDataException("The decoded mask source does not match its reviewed size.");
                var mask = InpaintMaskModel.ForSource(width, height);
                var overlay = new WriteableBitmap(mask.Width, mask.Height);
                double scale = InpaintDisplayMax / Math.Max(width, height);
                _inpaintCanvas.Width = Math.Max(64, width * scale);
                _inpaintCanvas.Height = Math.Max(64, height * scale);
                _inpaintSourceImage.Source = bitmap;
                _inpaintOverlayImage.Source = overlay;
                _inpaintMask = mask;
                _inpaintOverlay = overlay;
                _inpaintReviewedSource = reviewed;
                _cutoutSourcePreview.Source = bitmap; // same decoded review; no file reopen
                _cutoutSourcePreview.Visibility = Visibility.Visible;
                _inpaintCanvas.Visibility = Visibility.Visible;
                RefreshInpaintStampControls();
                RefreshInpaintOverlay();
            }
            catch (Exception)
            {
                if (Current()) _inpaintCoverage.Text = T("This source could not be reviewed for masking. Choose a supported local image up to 25 MiB.",
                    "Non è stato possibile verificare questa immagine per la mascheratura. Scegli un’immagine locale supportata fino a 25 MiB.");
            }
        }

        private void OnInpaintPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!CanChangeInpaintMask() || _inpaintMask is not { } mask
                || !_inpaintCanvas.CapturePointer(e.Pointer)) return;
            if (!mask.BeginEdit())
            {
                _inpaintCanvas.ReleasePointerCapture(e.Pointer);
                return;
            }
            _inpaintDrawing = true;
            RefreshInpaintStampAvailability();
            _inpaintPointerId = e.Pointer.PointerId;
            _inpaintStrokeVisit = _editVisit;
            (double x, double y) = ToCell(e);
            _inpaintLast = (x, y);
            Paint(e, x, y, x, y);
            e.Handled = true;
        }

        private void OnInpaintPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_inpaintDrawing || _inpaintPointerId != e.Pointer.PointerId || _inpaintLast is not { } last) return;
            if (_inpaintStrokeVisit != _editVisit || _operations.IsBusy
                || _inpaintReviewedSource is not { } snapshot || !OwnsInpaintSnapshot(snapshot, _editVisit))
            {
                FinishInpaintStroke();
                return;
            }
            (double x, double y) = ToCell(e);
            Paint(e, last.X, last.Y, x, y);
            _inpaintLast = (x, y);
            e.Handled = true;
        }

        private void OnInpaintPointerEnd(object sender, PointerRoutedEventArgs e)
        {
            if (_inpaintDrawing && _inpaintPointerId == e.Pointer.PointerId) FinishInpaintStroke();
        }

        private void FinishInpaintStroke()
        {
            if (!_inpaintDrawing) return;
            _inpaintDrawing = false;
            _inpaintLast = null;
            _inpaintMask?.EndEdit();
            RefreshInpaintStampAvailability();
            try { _inpaintCanvas.ReleasePointerCaptures(); } catch { }
            RefreshInpaintCoverage();
        }

        private void RetireInpaintStampControls()
        {
            _inpaintStampScope = null;
            _inpaintStampHost.Visibility = Visibility.Collapsed;
            _inpaintStampHost.Children.Clear();
        }

        private void RefreshInpaintStampAvailability()
        {
            if (_inpaintStampScope is { } scope)
                scope.Apply.IsEnabled = !_operations.IsBusy && !_inpaintDrawing;
        }

        private void RefreshInpaintStampControls()
        {
            long visit = _editVisit;
            if (!_createLoaded || Visibility != Visibility.Visible || _selectedMode != "Edit" || !InpaintMode
                || _inpaintReviewedSource is not { } snapshot || _inpaintMask is not { } mask
                || _inpaintSourceImage.Source is not BitmapImage image || !OwnsInpaintSnapshot(snapshot, visit))
            {
                if (_inpaintStampScope is not null) RetireInpaintStampControls();
                return;
            }
            if (_inpaintStampScope is { } current && current.Visit == visit && ReferenceEquals(current.Snapshot, snapshot)
                && ReferenceEquals(current.Mask, mask) && ReferenceEquals(current.Image, image))
            {
                RefreshInpaintStampAvailability();
                return;
            }
            RetireInpaintStampControls();

            var x = new TextBox { Header = T($"X pixel (0–{snapshot.Width - 1})", $"Pixel X (0–{snapshot.Width - 1})"), MaxLength = 11 };
            var y = new TextBox { Header = T($"Y pixel (0–{snapshot.Height - 1})", $"Pixel Y (0–{snapshot.Height - 1})"), MaxLength = 11 };
            var apply = new Button { Content = T("Apply brush once", "Applica pennello una volta") };
            AutomationProperties.SetAutomationId(x, "Create_Inpaint_StampX");
            AutomationProperties.SetAutomationId(y, "Create_Inpaint_StampY");
            AutomationProperties.SetName(x, (string)x.Header);
            AutomationProperties.SetName(y, (string)y.Header);
            AutomationProperties.SetAutomationId(apply, "Create_Inpaint_ApplyStamp");
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            var body = new StackPanel
            {
                Spacing = 6, Children =
                {
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = T("Use original image coordinates from the top left. The current Paint or Erase tool and brush size apply to the mask grid.",
                            "Usa le coordinate dell’immagine originale, a partire dall’angolo in alto a sinistra. Lo strumento Disegna o Cancella e la dimensione del pennello si applicano alla griglia della maschera.")
                    },
                    x, y, apply, status
                }
            };
            var expander = new Expander { Header = T("Position brush by pixel", "Posiziona pennello per pixel"), Content = body };
            var scope = new InpaintStampScope(snapshot, mask, image, visit, apply);
            apply.Click += (_, _) => ApplyInpaintStamp(scope, x.Text, y.Text, status);
            _inpaintStampScope = scope;
            _inpaintStampHost.Children.Add(expander);
            _inpaintStampHost.Visibility = Visibility.Visible;
            RefreshInpaintStampAvailability();
        }

        private void ApplyInpaintStamp(InpaintStampScope scope, string x, string y, TextBlock status)
        {
            if (!OwnsStamp()) return;
            double brush = _inpaintBrush.Value;
            if (!TryInpaintPixel(x, scope.Snapshot.Width, out int pixelX)
                || !TryInpaintPixel(y, scope.Snapshot.Height, out int pixelY)
                || !double.IsFinite(brush) || brush is < 1 or > 100)
            {
                status.Text = T("Enter whole pixel coordinates within the ranges and use a valid brush size.",
                    "Inserisci coordinate intere nei limiti indicati e usa una dimensione valida del pennello.");
                return;
            }
            bool erase = _inpaintEraseTool.IsChecked == true;
            if (!OwnsStamp()) return;
            double maskX = (pixelX + 0.5) * scope.Mask.Width / scope.Snapshot.Width;
            double maskY = (pixelY + 0.5) * scope.Mask.Height / scope.Snapshot.Height;
            bool applied = false;
            ChangeInpaintMask(mask =>
            {
                if (!ReferenceEquals(mask, scope.Mask)) return;
                mask.Stamp(maskX, maskY, mask.RadiusFor(brush), erase);
                applied = true;
            });
            if (applied && OwnsStamp())
                status.Text = T($"Brush applied at X {pixelX}, Y {pixelY}.", $"Pennello applicato a X {pixelX}, Y {pixelY}.");

            bool OwnsStamp() => ReferenceEquals(_inpaintStampScope, scope) && scope.Apply.IsLoaded && scope.Apply.IsEnabled
                && CanChangeInpaintMask() && OwnsInpaintSnapshot(scope.Snapshot, scope.Visit)
                && ReferenceEquals(_inpaintMask, scope.Mask) && ReferenceEquals(_inpaintSourceImage.Source, scope.Image);
        }

        private static bool TryInpaintPixel(string text, int limit, out int coordinate)
        {
            coordinate = 0;
            if (text.Length is < 1 or > 10) return false;
            foreach (char c in text)
                if (c is < '0' or > '9') return false;
            return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out coordinate) && coordinate < limit;
        }

        private bool CanChangeInpaintMask() => !_inpaintDrawing && !_operations.IsBusy
            && _inpaintReviewedSource is { } snapshot && OwnsInpaintSnapshot(snapshot, _editVisit);

        private void ChangeInpaintMask(Action<InpaintMaskModel> change)
        {
            if (!CanChangeInpaintMask() || _inpaintMask is not { } mask || !mask.BeginEdit()) return;
            try { change(mask); }
            finally { mask.EndEdit(); }
            RefreshInpaintOverlay();
        }

        private void MoveInpaintMaskHistory(bool redo)
        {
            if (!CanChangeInpaintMask() || _inpaintMask is not { } mask) return;
            if (redo ? mask.Redo() : mask.Undo()) RefreshInpaintOverlay();
        }

        private (double X, double Y) ToCell(PointerRoutedEventArgs e)
        {
            Windows.Foundation.Point p = e.GetCurrentPoint(_inpaintCanvas).Position;
            double w = Math.Max(1, _inpaintCanvas.ActualWidth), h = Math.Max(1, _inpaintCanvas.ActualHeight);
            return (Math.Clamp(p.X / w, 0, 1) * _inpaintMask!.Width, Math.Clamp(p.Y / h, 0, 1) * _inpaintMask.Height);
        }

        private void Paint(PointerRoutedEventArgs e, double x0, double y0, double x1, double y1)
        {
            // The right mouse button always erases, so a quick correction does not need the tool switch.
            bool erase = _inpaintEraseTool.IsChecked == true || e.GetCurrentPoint(_inpaintCanvas).Properties.IsRightButtonPressed;
            _inpaintMask!.StampLine(x0, y0, x1, y1, _inpaintMask.RadiusFor(_inpaintBrush.Value), erase);
            RefreshInpaintOverlay();
        }

        private void RefreshInpaintOverlay()
        {
            if (_inpaintMask == null || _inpaintOverlay == null) { RefreshInpaintCoverage(); return; }
            using Stream pixels = _inpaintOverlay.PixelBuffer.AsStream();
            var row = new byte[_inpaintMask.Width * 4];
            for (int y = 0; y < _inpaintMask.Height; y++)
            {
                for (int x = 0; x < _inpaintMask.Width; x++)
                {
                    bool painted = _inpaintMask[x, y] >= 128;
                    int i = x * 4;
                    row[i] = painted ? (byte)40 : (byte)0;       // B
                    row[i + 1] = painted ? (byte)40 : (byte)0;   // G
                    row[i + 2] = painted ? (byte)230 : (byte)0;  // R
                    row[i + 3] = painted ? (byte)255 : (byte)0;  // A (premultiplied)
                }
                pixels.Write(row, 0, row.Length);
            }
            _inpaintOverlay.Invalidate();
            RefreshInpaintCoverage();
        }

        private void RefreshInpaintCoverage()
        {
            _inpaintCoverage.Text = CreateInpaintPresenter.Coverage(_inpaintMask != null, _inpaintMask?.PaintedFraction ?? 0);
            _inpaintUndo.IsEnabled = _inpaintMask?.CanUndo == true;
            _inpaintRedo.IsEnabled = _inpaintMask?.CanRedo == true;
        }

        /// <summary>Adds the mask and edge blend to an inpaint request, or throws the reason the run must not start.</summary>
        private void ApplyInpaintRequest(PaRuX.Contracts.MediaJobRequest request)
        {
            string? blocked = CreateInpaintPresenter.BlockingReason(
                !string.IsNullOrEmpty(_editSourcePath) && _inpaintMask != null,
                string.IsNullOrWhiteSpace(_editPrompt.Text),
                _inpaintMask?.PaintedFraction ?? 0);
            if (blocked != null) throw new InvalidOperationException(blocked);
            request.MaskImageBase64 = Convert.ToBase64String(_inpaintMask!.ToPng());
            request.MaskGrowPixels = (int)Math.Clamp(double.IsNaN(_inpaintGrow.Value) ? 6 : _inpaintGrow.Value, 0, 64);
            ApplyLoraStack(request);
        }

        private void ToggleInpaintComparison()
        {
            if (_operations.IsBusy || _inpaintComparison is not { } review
                || _inpaintCompare.Visibility != Visibility.Visible || _inpaintResultStrip.Visibility != Visibility.Visible
                || !OwnsInpaintSnapshot(review.Snapshot, review.Visit)
                || !ReferenceEquals(_inpaintSourceImage.Source, review.Original)) return;

            bool showingResult = ReferenceEquals(_inpaintResultImage.Source, review.Result);
            if (!showingResult && !ReferenceEquals(_inpaintResultImage.Source, review.Original)) return;
            var displayed = showingResult ? review.Original : review.Result;
            _inpaintResultImage.Source = displayed;
            if (!ReferenceEquals(_inpaintComparison, review) || !OwnsInpaintSnapshot(review.Snapshot, review.Visit)
                || !ReferenceEquals(_inpaintResultImage.Source, displayed)) return;
            _inpaintCompare.Content = showingResult ? T("Show result", "Mostra risultato") : T("Show original", "Mostra originale");
            AutomationProperties.SetName(_inpaintResultImage, showingResult
                ? T("Original image before inpainting", "Immagine originale prima del ritocco")
                : T("Inpainted result", "Risultato dell'inpainting"));
            _inpaintResultCaption.Text = showingResult
                ? T("Original image before inpainting. The mask and output are unchanged.",
                    "Immagine originale prima del ritocco. La maschera e il risultato sono invariati.")
                : review.ResultCaption;
        }

        private void RetireInpaintComparison()
        {
            long retired = ++_inpaintResultRequest;
            var review = _inpaintComparison;
            _inpaintComparison = null;
            _inpaintCompare.Visibility = Visibility.Collapsed;
            if (retired != _inpaintResultRequest) return;
            _inpaintCompare.Content = T("Show original", "Mostra originale");
            if (retired != _inpaintResultRequest) return;
            if (review is not null && ReferenceEquals(_inpaintResultImage.Source, review.Original))
            {
                _inpaintResultImage.Source = review.Result;
                if (retired != _inpaintResultRequest || !ReferenceEquals(_inpaintResultImage.Source, review.Result)) return;
                _inpaintResultCaption.Text = review.ResultCaption;
                AutomationProperties.SetName(_inpaintResultImage, T("Inpainted result", "Risultato dell'inpainting"));
            }
        }

        /// <summary>Shows the finished image in the result strip under the canvas.</summary>
        private async Task ShowInpaintResultAsync(string path, Func<bool> stillCurrent)
        {
            if (!stillCurrent()) return;
            long request = unchecked(_inpaintResultRequest + 1);
            RetireInpaintComparison();
            bool Current() => request == _inpaintResultRequest && stillCurrent();
            if (!Current()) return;
            long visit = _editVisit;
            var snapshot = _inpaintReviewedSource;
            var original = _inpaintSourceImage.Source as BitmapImage;
            _inpaintResultImage.Source = null;
            if (!Current()) return;
            _inpaintResultStrip.Visibility = Visibility.Collapsed;
            try
            {
                if (!Current()) return;
                Windows.Storage.StorageFile file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
                if (!Current()) return;
                using IRandomAccessStream stream = await file.OpenAsync(Windows.Storage.FileAccessMode.Read);
                if (!Current()) return;
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                if (!Current()) return;

                string caption = CreateInpaintPresenter.ResultCaption(path);
                _inpaintResultImage.Source = bitmap;
                if (!Current()) return;
                _inpaintResultCaption.Text = caption;
                _inpaintResultStrip.Visibility = Visibility.Visible;
                if (Current() && snapshot is not null && original is not null && OwnsInpaintSnapshot(snapshot, visit)
                    && ReferenceEquals(_inpaintSourceImage.Source, original) && ReferenceEquals(_inpaintResultImage.Source, bitmap)
                    && bitmap.PixelWidth == snapshot.Width && bitmap.PixelHeight == snapshot.Height)
                {
                    _inpaintComparison = new(snapshot, visit, original, bitmap, caption);
                    _inpaintCompare.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                if (!Current()) return;
                _inpaintResultCaption.Text = T("The result was saved but could not be previewed: ", "Il risultato è stato salvato ma non è stato possibile mostrarne l'anteprima: ") + ex.Message;
                _inpaintResultStrip.Visibility = Visibility.Visible;
            }
        }
    }
}
