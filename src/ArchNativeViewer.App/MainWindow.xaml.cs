using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ArchNativeViewer.App.Controls;
using ArchNativeViewer.App.ViewModels;
using ArchNativeViewer.Core.Models;
using ArchNativeViewer.Core.Rendering;
using ArchNativeViewer.Core.Scene;
using Microsoft.Win32;
using SkiaSharp;

namespace ArchNativeViewer.App;

public partial class MainWindow : Window
{
    private readonly CadSceneRenderer _renderer = new();
    private readonly CadRenderOptions _renderOptions = new();
    private readonly List<DocumentTabState> _tabs = new();
    private readonly ObservableCollection<LayerItemVm> _filteredLayers = new();
    private List<LayerItemVm> _allLayers = new();

    private DocumentTabState? _activeTab;
    private ViewerToolMode _toolMode = ViewerToolMode.SelectPan;
    private bool _snapEnabled = true;

    // Mouse interaction state
    private bool _isPanning;
    private Point _lastMousePx;
    private DateTime _lastMiddleDownTime = DateTime.MinValue;
    private bool _isDraggingZoomBox;
    private (double X, double Y) _zoomBoxStartWorld;
    private bool _mouseMovedSinceDown;
    private Point _leftDownPx;
    private bool _measureFinished;

    // Zero-lag interactive pan/zoom frame cache (instant <1ms blit on heavy scenes + crisp vector settle!)
    private SKSurface? _baseSurface;
    private SKImage? _cachedBaseImage;
    private CadCamera? _cachedCam;
    private DocumentTabState? _cachedTab;
    private int _cachedLayoutIdx = -1;
    private int _cachedW, _cachedH;
    private bool _cachedDark, _cachedLw, _cachedGrid;
    private int _cachedSelId = -1;
    private int _layerRevision;
    private int _cachedLayerRev = -1;
    private long _lastCrispRenderMs;
    private bool _isInteractiveMotion;
    private readonly DispatcherTimer _crispSettleTimer;

    public MainWindow(string[] startupArgs)
    {
        InitializeComponent();
        LstLayers.ItemsSource = _filteredLayers;

        _crispSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _crispSettleTimer.Tick += (_, _) =>
        {
            _crispSettleTimer.Stop();
            if (_isInteractiveMotion)
            {
                _isInteractiveMotion = false;
                CadCanvas.InvalidateVisual();
            }
        };

        Closed += (_, _) =>
        {
            _crispSettleTimer.Stop();
            _cachedBaseImage?.Dispose();
            _baseSurface?.Dispose();
            _renderer.Dispose();
        };

        Loaded += async (_, _) =>
        {
            if (startupArgs.Length > 0)
            {
                foreach (string arg in startupArgs)
                {
                    if (File.Exists(arg))
                        await OpenFileAsync(arg);
                }
            }
        };
    }

    private float DpiScale => (float)VisualTreeHelper.GetDpi(this).DpiScaleX;

    #region File Loading & Tabs

    private async void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "打开 CAD / 天正建筑图纸",
            Filter = "CAD 图纸 (*.dwg;*.dxf)|*.dwg;*.dxf|DWG 图纸 (*.dwg)|*.dwg|DXF 图纸 (*.dxf)|*.dxf|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true)
        {
            foreach (string path in dlg.FileNames)
                await OpenFileAsync(path);
        }
    }

    private async Task OpenFileAsync(string filePath)
    {
        // Focus existing tab if already open
        var existing = _tabs.FirstOrDefault(t => string.Equals(t.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            SwitchToTab(existing);
            return;
        }

        LoadingOverlay.Visibility = Visibility.Visible;
        TxtLoadingStatus.Text = $"正在原生直读 {Path.GetFileName(filePath)} ...";

        try
        {
            CadSceneDocument doc = await Task.Run(() => CadSceneBuilder.LoadFile(filePath));
            var tab = new DocumentTabState
            {
                FilePath = filePath,
                Title = Path.GetFileName(filePath),
                Document = doc,
                ActiveLayoutIndex = 0
            };
            _tabs.Add(tab);
            RebuildTabBar();
            SwitchToTab(tab);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开图纸：\n{filePath}\n\n错误详情：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void SwitchToTab(DocumentTabState? tab)
    {
        _activeTab = tab;
        ClearMeasurements();
        _renderOptions.SelectedEntityId = tab?.SelectedEntityId ?? -1;
        _renderOptions.HoveredEntityId = -1;

        if (tab == null)
        {
            WelcomeOverlay.Visibility = Visibility.Visible;
            HudBadge.Visibility = Visibility.Collapsed;
            _allLayers.Clear();
            _filteredLayers.Clear();
            LayoutBarPanel.Children.Clear();
            TxtLayerCount.Text = "0 层";
            TxtPrimitives.Text = "";
            // Release offscreen frame cache & strong reference to closed scene document (#28)
            _crispSettleTimer.Stop();
            _isInteractiveMotion = false;
            _cachedBaseImage?.Dispose();
            _cachedBaseImage = null;
            _baseSurface?.Dispose();
            _baseSurface = null;
            _cachedTab = null;
            _cachedCam = null;
            _cachedW = _cachedH = 0;
            ShowDocumentOverview();
            RebuildTabBar();
            CadCanvas.InvalidateVisual();
            return;
        }

        WelcomeOverlay.Visibility = Visibility.Collapsed;
        HudBadge.Visibility = Visibility.Visible;

        var r = tab.Document.Report;
        string cacheTag = r.LoadedFromCache ? "⚡ 极速缓存秒开 · " : "";
        if (r.TArchTotalCount > 0)
        {
            TxtHudSummary.Text = $"{cacheTag}原生天正引擎 · {r.FormatVersion} · {r.TotalMs} ms · 天正建筑 {r.TArchDecodedCount}/{r.TArchTotalCount} 已原生解析（零依赖不打散）";
        }
        else if (r.ProxyGraphicsDecodedCount > 0)
        {
            TxtHudSummary.Text = $"{cacheTag}原生直读 · {r.FormatVersion} · {r.TotalMs} ms · 代理矢量流 {r.ProxyGraphicsDecodedCount}";
        }
        else
        {
            TxtHudSummary.Text = $"{cacheTag}原生直读 · {r.FormatVersion} · {r.TotalMs} ms · 标准实体 {r.StandardEntityCount:N0}";
        }

        // Populate layers
        _allLayers = tab.Document.Layers
            .OrderByDescending(l => l.PrimitiveCount)
            .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .Select(l => new LayerItemVm(l, InvalidateSceneCache))
            .ToList();
        TxtLayerCount.Text = $"{_allLayers.Count} 层";
        ApplyLayerFilter();

        RebuildLayoutBar();
        RebuildTabBar();
        UpdatePrimitiveStats();

        if (!tab.CameraInitialized)
        {
            ZoomExtentsActive();
            tab.CameraInitialized = true;
        }

        if (tab.SelectedEntityId > 0)
            ShowEntityProperties(tab.SelectedEntityId);
        else
            ShowDocumentOverview();

        CadCanvas.InvalidateVisual();
    }

    private void RebuildTabBar()
    {
        TabBarPanel.Children.Clear();
        foreach (var tab in _tabs)
        {
            bool active = tab == _activeTab;
            var border = new Border
            {
                Background = new SolidColorBrush(active ? Color.FromRgb(32, 41, 56) : Color.FromRgb(22, 27, 37)),
                BorderBrush = new SolidColorBrush(active ? Color.FromRgb(34, 211, 238) : Color.FromRgb(44, 53, 71)),
                BorderThickness = new Thickness(1, 1, 1, active ? 2 : 1),
                CornerRadius = new CornerRadius(5, 5, 0, 0),
                Padding = new Thickness(10, 4, 6, 4),
                Margin = new Thickness(0, 3, 4, 0),
                Cursor = Cursors.Hand
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string icon = tab.Document.Report.TArchTotalCount > 0 ? "🏛 " : "📐 ";
            sp.Children.Add(new TextBlock
            {
                Text = icon + tab.Title,
                FontSize = 12,
                Foreground = new SolidColorBrush(active ? Color.FromRgb(230, 237, 247) : Color.FromRgb(142, 155, 174)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });

            var closeBtn = new Button
            {
                Content = "×",
                Width = 18,
                Height = 18,
                FontSize = 12,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(142, 155, 174)),
                Cursor = Cursors.Hand
            };
            var tabRef = tab;
            closeBtn.Click += (s, ev) =>
            {
                ev.Handled = true;
                CloseTab(tabRef);
            };
            sp.Children.Add(closeBtn);
            border.Child = sp;
            border.MouseLeftButtonDown += (_, _) => SwitchToTab(tabRef);
            TabBarPanel.Children.Add(border);
        }
    }

    private void CloseTab(DocumentTabState tab)
    {
        int idx = _tabs.IndexOf(tab);
        if (idx < 0) return;
        _tabs.RemoveAt(idx);
        if (_activeTab == tab)
        {
            SwitchToTab(_tabs.Count > 0 ? _tabs[Math.Min(idx, _tabs.Count - 1)] : null);
        }
        else
        {
            RebuildTabBar();
        }
    }

    private void RebuildLayoutBar()
    {
        LayoutBarPanel.Children.Clear();
        if (_activeTab == null) return;

        for (int i = 0; i < _activeTab.Document.Layouts.Count; i++)
        {
            int idx = i;
            bool isSel = idx == _activeTab.ActiveLayoutIndex;
            var btn = new Button
            {
                Content = _activeTab.Document.Layouts[i].LayoutName,
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(0, 2, 4, 2),
                FontSize = 11.5,
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(isSel ? Color.FromRgb(26, 59, 76) : Color.FromRgb(24, 30, 40)),
                Foreground = new SolidColorBrush(isSel ? Color.FromRgb(34, 211, 238) : Color.FromRgb(142, 155, 174)),
                BorderBrush = new SolidColorBrush(isSel ? Color.FromRgb(34, 211, 238) : Color.FromRgb(44, 53, 71)),
                BorderThickness = new Thickness(1)
            };
            btn.Click += (_, _) =>
            {
                if (_activeTab == null) return;
                _activeTab.ActiveLayoutIndex = idx;
                _activeTab.SelectedEntityId = -1;
                _renderOptions.SelectedEntityId = -1;
                ClearMeasurements();
                RebuildLayoutBar();
                ZoomExtentsActive();
                UpdatePrimitiveStats();
                ShowDocumentOverview();
            };
            LayoutBarPanel.Children.Add(btn);
        }
    }

    private void UpdatePrimitiveStats()
    {
        if (_activeTab == null) return;
        var l = _activeTab.ActiveLayout;
        string vpPrefix = l.IsPaperSpace && l.Viewports.Count > 0 ? $"视口 {l.Viewports.Count} · " : "";
        TxtPrimitives.Text = $"{vpPrefix}线 {l.Lines.Count:N0} · 折线 {l.Polylines.Count:N0} · 弧 {l.Arcs.Count:N0} · 字 {l.Texts.Count:N0}";
    }

    #endregion

    #region Skia Rendering & Camera

    private void InvalidateSceneCache()
    {
        _layerRevision++;
        _isInteractiveMotion = false;
        _crispSettleTimer.Stop();
        CadCanvas.InvalidateVisual();
    }

    private void CadCanvas_PaintSurface(object sender, SkiaPaintEventArgs e)
    {
        var canvas = e.Canvas;
        int w = e.PixelWidth;
        int h = e.PixelHeight;
        var bgCol = _renderOptions.DarkTheme ? new SKColor(0xFF14181F) : new SKColor(0xFFF8F9FB);

        if (_activeTab == null)
        {
            canvas.Clear(bgCol);
            return;
        }

        if (!_activeTab.CameraInitialized && w > 20 && h > 20)
        {
            var fb = _activeTab.ActiveLayout.FocusBounds.IsValid ? _activeTab.ActiveLayout.FocusBounds : _activeTab.ActiveLayout.Bounds;
            _activeTab.Camera.ZoomExtents(fb, w, h, 0.93);
            _activeTab.CameraInitialized = true;
        }

        var cam = _activeTab.Camera;
        bool cacheStateMatch = _cachedBaseImage != null && _cachedCam != null &&
            _cachedTab == _activeTab &&
            _cachedLayoutIdx == _activeTab.ActiveLayoutIndex &&
            _cachedW == w && _cachedH == h &&
            _cachedDark == _renderOptions.DarkTheme &&
            _cachedLw == _renderOptions.ShowLineWeights &&
            _cachedGrid == _renderOptions.ShowGrid &&
            _cachedSelId == _renderOptions.SelectedEntityId &&
            _cachedLayerRev == _layerRevision;

        bool exactCamMatch = cacheStateMatch &&
            Math.Abs(cam.CenterX - _cachedCam!.CenterX) < 1e-6 &&
            Math.Abs(cam.CenterY - _cachedCam.CenterY) < 1e-6 &&
            Math.Abs(cam.Scale - _cachedCam.Scale) < 1e-12;

        if (exactCamMatch)
        {
            // Instant <0.5ms blit for overlay-only updates (measure preview, OSNAP, zoom-box drag)
            canvas.DrawImage(_cachedBaseImage!, 0, 0);
            _renderer.RenderOverlaysOnly(canvas, w, h, cam, _renderOptions);
            TxtZoom.Text = $"缩放: {cam.Scale * 100.0:F2}%";
            return;
        }

        if (_isInteractiveMotion && cacheStateMatch && _lastCrispRenderMs > 18)
        {
            // Zero-lag 120 FPS interactive pan/zoom transform-blit while dragging or scrolling heavy drawings
            float ratio = (float)(cam.Scale / _cachedCam!.Scale);
            if (ratio > 0.08f && ratio < 12.0f)
            {
                cam.WorldToScreen(_cachedCam.CenterX, _cachedCam.CenterY, w, h, out float nx, out float ny);
                canvas.Clear(bgCol);
                canvas.Save();
                canvas.Translate(nx - w * 0.5f * ratio, ny - h * 0.5f * ratio);
                canvas.Scale(ratio, ratio);
                canvas.DrawImage(_cachedBaseImage!, 0, 0);
                canvas.Restore();
                _renderer.RenderOverlaysOnly(canvas, w, h, cam, _renderOptions);
                TxtZoom.Text = $"缩放: {cam.Scale * 100.0:F2}%";
                return;
            }
        }

        // Full razor-sharp vector render into offscreen base surface
        if (_baseSurface == null || _cachedW != w || _cachedH != h)
        {
            _baseSurface?.Dispose();
            _baseSurface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        }

        var sw = Stopwatch.StartNew();
        _renderer.RenderBase(_baseSurface.Canvas, w, h, _activeTab.Document, _activeTab.ActiveLayout, cam, _renderOptions);
        sw.Stop();
        _lastCrispRenderMs = sw.ElapsedMilliseconds;

        _cachedBaseImage?.Dispose();
        _cachedBaseImage = _baseSurface.Snapshot();
        _cachedCam = cam.Clone();
        _cachedTab = _activeTab;
        _cachedLayoutIdx = _activeTab.ActiveLayoutIndex;
        _cachedW = w;
        _cachedH = h;
        _cachedDark = _renderOptions.DarkTheme;
        _cachedLw = _renderOptions.ShowLineWeights;
        _cachedGrid = _renderOptions.ShowGrid;
        _cachedSelId = _renderOptions.SelectedEntityId;
        _cachedLayerRev = _layerRevision;

        canvas.DrawImage(_cachedBaseImage, 0, 0);
        _renderer.RenderOverlaysOnly(canvas, w, h, cam, _renderOptions);
        TxtZoom.Text = $"缩放: {cam.Scale * 100.0:F2}%";
    }

    private void ZoomExtentsActive()
    {
        if (_activeTab == null) return;
        float dpi = DpiScale;
        float w = Math.Max(100f, (float)CadCanvas.ActualWidth * dpi);
        float h = Math.Max(100f, (float)CadCanvas.ActualHeight * dpi);
        var fb = _activeTab.ActiveLayout.FocusBounds.IsValid ? _activeTab.ActiveLayout.FocusBounds : _activeTab.ActiveLayout.Bounds;
        _activeTab.Camera.ZoomExtents(fb, w, h, 0.93);
        _isInteractiveMotion = false;
        _crispSettleTimer.Stop();
        CadCanvas.InvalidateVisual();
    }

    private (float PxX, float PxY, float ViewW, float ViewH) GetCanvasPixels(Point wpfPt)
    {
        float dpi = DpiScale;
        return ((float)wpfPt.X * dpi, (float)wpfPt.Y * dpi, (float)CadCanvas.ActualWidth * dpi, (float)CadCanvas.ActualHeight * dpi);
    }

    #endregion

    #region Mouse & Keyboard Interaction

    private void CadCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_activeTab == null) return;
        var (px, py, vw, vh) = GetCanvasPixels(e.GetPosition(CadCanvas));
        double factor = e.Delta > 0 ? 1.18 : (1.0 / 1.18);
        _activeTab.Camera.ZoomAt(px, py, vw, vh, factor);
        _isInteractiveMotion = true;
        _crispSettleTimer.Stop();
        _crispSettleTimer.Start();
        CadCanvas.InvalidateVisual();
    }

    private void CadCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_activeTab == null) return;
        Point pt = e.GetPosition(CadCanvas);
        var (px, py, vw, vh) = GetCanvasPixels(pt);
        _activeTab.Camera.ScreenToWorld(px, py, vw, vh, out double wx, out double wy);

        if (e.ChangedButton == MouseButton.Middle)
        {
            // Double-click middle button = Zoom Extents (classic AutoCAD muscle memory!)
            var now = DateTime.UtcNow;
            if ((now - _lastMiddleDownTime).TotalMilliseconds < 320)
            {
                ZoomExtentsActive();
                _lastMiddleDownTime = DateTime.MinValue;
                return;
            }
            _lastMiddleDownTime = now;
            _isPanning = true;
            _lastMousePx = pt;
            CadCanvas.CaptureMouse();
            CadCanvas.Cursor = Cursors.SizeAll;
            return;
        }

        if (e.ChangedButton == MouseButton.Right)
        {
            if (_toolMode is ViewerToolMode.MeasureDistance or ViewerToolMode.MeasureArea)
            {
                // Finish current measurement segment cleanly without restarting preview on next mouse move (#29)
                _measureFinished = true;
                _renderOptions.MeasurePreviewPoint = null;
                CadCanvas.InvalidateVisual();
                return;
            }
            _isPanning = true;
            _lastMousePx = pt;
            CadCanvas.CaptureMouse();
            CadCanvas.Cursor = Cursors.SizeAll;
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            _leftDownPx = pt;
            _mouseMovedSinceDown = false;

            if (_toolMode == ViewerToolMode.ZoomBox)
            {
                _isDraggingZoomBox = true;
                _zoomBoxStartWorld = (wx, wy);
                CadCanvas.CaptureMouse();
            }
            else if (_toolMode is ViewerToolMode.MeasureDistance or ViewerToolMode.MeasureArea)
            {
                if (_measureFinished)
                {
                    _renderOptions.MeasurePoints.Clear();
                    _measureFinished = false;
                }
                var target = _renderOptions.SnapPoint ?? (wx, wy);
                _renderOptions.MeasurePoints.Add(target);
                _renderOptions.MeasurePreviewPoint = target;
                CadCanvas.InvalidateVisual();
            }
            else
            {
                // Allow left-drag panning while keeping left-click for object selection
                _isPanning = true;
                _lastMousePx = pt;
                CadCanvas.CaptureMouse();
            }
        }
    }

    private void CadCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_activeTab == null) return;
        Point pt = e.GetPosition(CadCanvas);
        var (px, py, vw, vh) = GetCanvasPixels(pt);
        _activeTab.Camera.ScreenToWorld(px, py, vw, vh, out double wx, out double wy);
        TxtCoords.Text = $"X: {wx:F1}   Y: {wy:F1}";

        if (_isPanning)
        {
            double dx = pt.X - _lastMousePx.X;
            double dy = pt.Y - _lastMousePx.Y;
            if (Math.Abs(pt.X - _leftDownPx.X) > 3 || Math.Abs(pt.Y - _leftDownPx.Y) > 3)
                _mouseMovedSinceDown = true;

            float dpi = DpiScale;
            _activeTab.Camera.CenterX -= (dx * dpi) / _activeTab.Camera.Scale;
            _activeTab.Camera.CenterY += (dy * dpi) / _activeTab.Camera.Scale;
            _lastMousePx = pt;
            _isInteractiveMotion = true;
            _crispSettleTimer.Stop();
            _crispSettleTimer.Start();
            CadCanvas.InvalidateVisual();
            return;
        }

        if (_isDraggingZoomBox)
        {
            _renderOptions.ZoomBoxWorld = (_zoomBoxStartWorld.X, _zoomBoxStartWorld.Y, wx, wy);
            CadCanvas.InvalidateVisual();
            return;
        }

        if (_toolMode is ViewerToolMode.MeasureDistance or ViewerToolMode.MeasureArea)
        {
            double snapTol = 14.0 / _activeTab.Camera.Scale;
            _renderOptions.SnapPoint = _snapEnabled
                ? CadSceneRenderer.FindSnapPoint(_activeTab.Document, _activeTab.ActiveLayout, wx, wy, snapTol)
                : null;
            if (!_measureFinished && _renderOptions.MeasurePoints.Count > 0)
                _renderOptions.MeasurePreviewPoint = _renderOptions.SnapPoint ?? (wx, wy);
            CadCanvas.InvalidateVisual();
        }
        else
        {
            _renderOptions.SnapPoint = null;
        }
    }

    private void CadCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_activeTab == null) return;
        Point pt = e.GetPosition(CadCanvas);
        var (px, py, vw, vh) = GetCanvasPixels(pt);
        _activeTab.Camera.ScreenToWorld(px, py, vw, vh, out double wx, out double wy);

        if (_isPanning)
        {
            _isPanning = false;
            CadCanvas.ReleaseMouseCapture();
            CadCanvas.Cursor = Cursors.Arrow;

            // If left click without drag -> pick entity & show native properties!
            if (e.ChangedButton == MouseButton.Left && !_mouseMovedSinceDown && _toolMode == ViewerToolMode.SelectPan)
            {
                double hitTol = 10.0 / _activeTab.Camera.Scale;
                int hitId = CadSceneRenderer.HitTest(_activeTab.Document, _activeTab.ActiveLayout, wx, wy, hitTol);
                _activeTab.SelectedEntityId = hitId;
                _renderOptions.SelectedEntityId = hitId;
                if (hitId > 0)
                    ShowEntityProperties(hitId);
                else
                    ShowDocumentOverview();
                _isInteractiveMotion = false;
                _crispSettleTimer.Stop();
                CadCanvas.InvalidateVisual();
            }
            else if (_isInteractiveMotion)
            {
                _isInteractiveMotion = false;
                _crispSettleTimer.Stop();
                CadCanvas.InvalidateVisual();
            }
            return;
        }

        if (_isDraggingZoomBox && e.ChangedButton == MouseButton.Left)
        {
            _isDraggingZoomBox = false;
            CadCanvas.ReleaseMouseCapture();
            _renderOptions.ZoomBoxWorld = null;

            var zb = CadBounds.Empty;
            zb.Expand(_zoomBoxStartWorld.X, _zoomBoxStartWorld.Y);
            zb.Expand(wx, wy);
            if (zb.Width > 1 && zb.Height > 1)
            {
                _activeTab.Camera.ZoomExtents(zb, vw, vh, 0.94);
            }
            SetToolMode(ViewerToolMode.SelectPan);
            CadCanvas.InvalidateVisual();
        }
    }

    private void CadCanvas_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_renderOptions.SnapPoint != null)
        {
            _renderOptions.SnapPoint = null;
            CadCanvas.InvalidateVisual();
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        // Don't hijack typing inside search/filter text boxes
        if (Keyboard.FocusedElement is TextBox)
        {
            if (e.Key == Key.Escape) Keyboard.ClearFocus();
            return;
        }

        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) { BtnOpen_Click(this, new RoutedEventArgs()); return; }
        if (e.Key == Key.E && Keyboard.Modifiers == ModifierKeys.Control) { BtnExportPng_Click(this, new RoutedEventArgs()); return; }

        switch (e.Key)
        {
            case Key.Escape:
                _measureFinished = false;
                if (_isDraggingZoomBox || _isPanning)
                {
                    _isDraggingZoomBox = false;
                    _isPanning = false;
                    _renderOptions.ZoomBoxWorld = null;
                    CadCanvas.ReleaseMouseCapture();
                    CadCanvas.Cursor = Cursors.Arrow;
                }
                ClearMeasurements();
                SetToolMode(ViewerToolMode.SelectPan);
                if (_activeTab != null)
                {
                    _activeTab.SelectedEntityId = -1;
                    _renderOptions.SelectedEntityId = -1;
                    ShowDocumentOverview();
                    CadCanvas.InvalidateVisual();
                }
                break;
            case Key.F:
                ZoomExtentsActive();
                break;
            case Key.Z:
                SetToolMode(ViewerToolMode.ZoomBox);
                break;
            case Key.D:
                SetToolMode(ViewerToolMode.MeasureDistance);
                break;
            case Key.A:
                SetToolMode(ViewerToolMode.MeasureArea);
                break;
            case Key.S:
                BtnSnap.IsChecked = !(BtnSnap.IsChecked == true);
                BtnSnap_Click(this, new RoutedEventArgs());
                break;
            case Key.T:
                BtnTheme.IsChecked = !(BtnTheme.IsChecked == true);
                BtnTheme_Click(this, new RoutedEventArgs());
                break;
            case Key.G:
                BtnGrid.IsChecked = !(BtnGrid.IsChecked == true);
                BtnGrid_Click(this, new RoutedEventArgs());
                break;
            case Key.W:
                BtnLineWeight.IsChecked = !(BtnLineWeight.IsChecked == true);
                BtnLineWeight_Click(this, new RoutedEventArgs());
                break;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (string f in files)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext == ".dwg" || ext == ".dxf")
                    await OpenFileAsync(f);
            }
        }
    }

    #endregion

    #region Toolbar Actions & Search

    private void SetToolMode(ViewerToolMode mode)
    {
        _toolMode = mode;
        BtnModeSelect.IsChecked = mode == ViewerToolMode.SelectPan;
        BtnModeZoomBox.IsChecked = mode == ViewerToolMode.ZoomBox;
        BtnModeDist.IsChecked = mode == ViewerToolMode.MeasureDistance;
        BtnModeArea.IsChecked = mode == ViewerToolMode.MeasureArea;

        _renderOptions.MeasureAreaMode = mode == ViewerToolMode.MeasureArea;
        if (mode is ViewerToolMode.SelectPan or ViewerToolMode.ZoomBox)
            ClearMeasurements();

        CadCanvas.Cursor = mode == ViewerToolMode.SelectPan ? Cursors.Arrow : Cursors.Cross;
        TxtStatusHint.Text = mode switch
        {
            ViewerToolMode.ZoomBox => "框选放大：按住左键拖拽框选目标区域 · Esc 取消",
            ViewerToolMode.MeasureDistance => "测距模式：依次左键点击测点（自动吸附端点），右键结束，Esc 清除",
            ViewerToolMode.MeasureArea => "测面积模式：依次左键点击多边形角点，右键闭合读数，Esc 清除",
            _ => "滚轮缩放 · 中键/右键拖拽平移 · 双击中键全图 · 左键点选查看天正原生属性"
        };
        CadCanvas.InvalidateVisual();
    }

    private void ClearMeasurements()
    {
        _renderOptions.MeasurePoints.Clear();
        _renderOptions.MeasurePreviewPoint = null;
        _renderOptions.SnapPoint = null;
    }

    private void BtnModeSelect_Click(object sender, RoutedEventArgs e) => SetToolMode(ViewerToolMode.SelectPan);
    private void BtnModeZoomBox_Click(object sender, RoutedEventArgs e) => SetToolMode(ViewerToolMode.ZoomBox);
    private void BtnModeDist_Click(object sender, RoutedEventArgs e) { ClearMeasurements(); SetToolMode(ViewerToolMode.MeasureDistance); }
    private void BtnModeArea_Click(object sender, RoutedEventArgs e) { ClearMeasurements(); SetToolMode(ViewerToolMode.MeasureArea); }
    private void BtnZoomExtents_Click(object sender, RoutedEventArgs e) => ZoomExtentsActive();

    private void BtnSnap_Click(object sender, RoutedEventArgs e)
    {
        _snapEnabled = BtnSnap.IsChecked == true;
        if (!_snapEnabled) _renderOptions.SnapPoint = null;
        CadCanvas.InvalidateVisual();
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        _renderOptions.DarkTheme = BtnTheme.IsChecked == true;
        TxtThemeLabel.Text = _renderOptions.DarkTheme ? "🌙 深色底" : "☀ 白底打印";
        CadCanvas.InvalidateVisual();
    }

    private void BtnGrid_Click(object sender, RoutedEventArgs e)
    {
        _renderOptions.ShowGrid = BtnGrid.IsChecked == true;
        CadCanvas.InvalidateVisual();
    }

    private void BtnLineWeight_Click(object sender, RoutedEventArgs e)
    {
        _renderOptions.ShowLineWeights = BtnLineWeight.IsChecked == true;
        CadCanvas.InvalidateVisual();
    }

    private void BtnTogglePanels_Click(object sender, RoutedEventArgs e)
    {
        bool showL = BtnToggleLayers.IsChecked == true;
        bool showR = BtnToggleProps.IsChecked == true;
        LeftLayerPanel.Visibility = showL ? Visibility.Visible : Visibility.Collapsed;
        ColLeftPanel.Width = showL ? new GridLength(250) : new GridLength(0);
        RightPropPanel.Visibility = showR ? Visibility.Visible : Visibility.Collapsed;
        ColRightPanel.Width = showR ? new GridLength(290) : new GridLength(0);
    }

    private void BtnExportPng_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "导出当前视图为高清 PNG",
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = Path.GetFileNameWithoutExtension(_activeTab.Title) + "_export.png"
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                float dpi = DpiScale;
                double srcPxW = Math.Max(1.0, CadCanvas.ActualWidth * dpi);
                double srcPxH = Math.Max(1.0, CadCanvas.ActualHeight * dpi);
                int w = Math.Max(1920, (int)(srcPxW * 1.5));
                int h = Math.Max(1080, (int)(srcPxH * 1.5));
                double scaleFactor = Math.Min(w / srcPxW, h / srcPxH);
                var exportCam = new CadCamera
                {
                    CenterX = _activeTab.Camera.CenterX,
                    CenterY = _activeTab.Camera.CenterY,
                    Scale = _activeTab.Camera.Scale * scaleFactor
                };
                _renderer.ExportPng(dlg.FileName, w, h, _activeTab.Document, _activeTab.ActiveLayout, exportCam, _renderOptions.DarkTheme, _renderOptions.ShowLineWeights);
                TxtStatusHint.Text = $"已导出高清 PNG：{dlg.FileName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"导出失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void BtnConvertVersion_Click(object sender, RoutedEventArgs e)
    {
        var win = new ConvertVersionWindow(_activeTab?.FilePath, OpenFileAsync)
        {
            Owner = this
        };
        win.ShowDialog();
    }

    private void TxtSearchText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SearchAndJump();
            e.Handled = true;
        }
    }

    private void BtnSearchNext_Click(object sender, RoutedEventArgs e) => SearchAndJump();

    private void SearchAndJump()
    {
        if (_activeTab == null) return;
        string kw = TxtSearchText.Text.Trim();
        if (string.IsNullOrEmpty(kw)) return;

        var hits = _activeTab.ActiveLayout.Texts
            .Where(t => t.Text.Contains(kw, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (hits.Count == 0)
        {
            TxtStatusHint.Text = $"未在当前空间找到包含 \"{kw}\" 的文字";
            return;
        }

        if (_activeTab.LastSearchHits.Count != hits.Count || _activeTab.LastSearchIndex < 0)
        {
            _activeTab.LastSearchHits.Clear();
            _activeTab.LastSearchHits.AddRange(hits);
            _activeTab.LastSearchIndex = 0;
        }
        else
        {
            _activeTab.LastSearchIndex = (_activeTab.LastSearchIndex + 1) % hits.Count;
        }

        var hit = hits[_activeTab.LastSearchIndex];
        float dpi = DpiScale;
        float vw = Math.Max(200f, (float)CadCanvas.ActualWidth * dpi);
        float vh = Math.Max(200f, (float)CadCanvas.ActualHeight * dpi);

        var focusBox = CadBounds.Empty;
        double pad = Math.Max(hit.Height * 12, 2500);
        focusBox.Expand(hit.X - pad, hit.Y - pad);
        focusBox.Expand(hit.X + pad, hit.Y + pad);
        _activeTab.Camera.ZoomExtents(focusBox, vw, vh, 0.85);

        _activeTab.SelectedEntityId = hit.EntityId;
        _renderOptions.SelectedEntityId = hit.EntityId;
        ShowEntityProperties(hit.EntityId);
        TxtStatusHint.Text = $"文字定位 ({_activeTab.LastSearchIndex + 1}/{hits.Count})：\"{hit.Text}\"";
        CadCanvas.InvalidateVisual();
    }

    #endregion

    #region Layer Filtering & Properties Inspector

    private void TxtLayerFilter_TextChanged(object sender, TextChangedEventArgs e) => ApplyLayerFilter();

    private void ApplyLayerFilter()
    {
        string kw = TxtLayerFilter.Text.Trim();
        _filteredLayers.Clear();
        foreach (var l in _allLayers)
        {
            if (string.IsNullOrEmpty(kw) || l.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                _filteredLayers.Add(l);
        }
    }

    private void BtnLayersAllOn_Click(object sender, RoutedEventArgs e)
    {
        foreach (var l in _allLayers) l.SetVisibleSilent(true);
        InvalidateSceneCache();
    }

    private void BtnLayersAllOff_Click(object sender, RoutedEventArgs e)
    {
        foreach (var l in _allLayers) l.SetVisibleSilent(false);
        InvalidateSceneCache();
    }

    private void BtnLayersInvert_Click(object sender, RoutedEventArgs e)
    {
        foreach (var l in _allLayers) l.SetVisibleSilent(!l.IsVisible);
        InvalidateSceneCache();
    }

    private void ShowDocumentOverview()
    {
        BadgeNativeTArch.Visibility = Visibility.Collapsed;
        TxtPropPanelTitle.Text = "图纸原生体检";

        if (_activeTab == null)
        {
            TxtPropPrimary.Text = "未打开图纸";
            TxtPropSubtitle.Text = "拖入任意 DWG/DXF 图纸或点击左上角“打开图纸”即可体验原生直读。";
            LstProperties.ItemsSource = null;
            return;
        }

        var r = _activeTab.Document.Report;
        TxtPropPrimary.Text = r.FileName;
        TxtPropSubtitle.Text = r.TArchTotalCount > 0
            ? "已启用天正建筑 T20 原生二进制直读引擎（零外部依赖、未打散原图）"
            : "标准 DWG/DXF 二进制直读模式";

        if (r.TArchTotalCount > 0) BadgeNativeTArch.Visibility = Visibility.Visible;

        var rows = new List<PropertyRowVm>
        {
            new() { Key = "文件大小", Value = $"{r.FileSizeBytes / 1024.0:F1} KB" },
            new() { Key = "DWG 版本", Value = r.FormatVersion },
            new() { Key = "总加载耗时", Value = $"{r.TotalMs} ms" },
            new() { Key = "  ├─ 直读解析", Value = $"{r.ReadDwgMs} ms" },
            new() { Key = "  ├─ 天正解码", Value = $"{r.DecodeTArchMs} ms" },
            new() { Key = "  └─ 场景构建", Value = $"{r.BuildSceneMs} ms" },
            new() { Key = "标准实体数", Value = r.StandardEntityCount.ToString("N0") },
            new() { Key = "天正原生对象", Value = $"{r.TArchDecodedCount} / {r.TArchTotalCount}" },
            new() { Key = "图层数量", Value = _activeTab.Document.Layers.Count.ToString() }
        };

        foreach (var kv in r.TArchClassCounts.OrderByDescending(x => x.Value))
        {
            int dec = r.TArchDecodedClassCounts.GetValueOrDefault(kv.Key);
            rows.Add(new PropertyRowVm
            {
                Key = $"  · {kv.Key}",
                Value = $"{dec} / {kv.Value}"
            });
        }

        LstProperties.ItemsSource = rows;
    }

    private void ShowEntityProperties(int entityId)
    {
        if (_activeTab == null || !_activeTab.ActiveLayout.Entities.TryGetValue(entityId, out var meta))
        {
            ShowDocumentOverview();
            return;
        }

        TxtPropPanelTitle.Text = "选中对象属性";
        BadgeNativeTArch.Visibility = meta.IsTArchNative ? Visibility.Visible : Visibility.Collapsed;
        TxtPropPrimary.Text = meta.DisplayName;
        TxtPropSubtitle.Text = $"类型：{meta.EntityType}  ·  句柄：{meta.HandleHex}";

        var rows = new List<PropertyRowVm>
        {
            new() { Key = "所在图层", Value = meta.LayerName },
            new() { Key = "解析模式", Value = meta.IsTArchNative ? "天正原生二进制" : "标准 CAD 图元" }
        };

        foreach (var kv in meta.Properties)
        {
            rows.Add(new PropertyRowVm { Key = kv.Key, Value = kv.Value });
        }

        if (meta.Bounds.IsValid)
        {
            rows.Add(new PropertyRowVm { Key = "包围盒宽 × 高", Value = $"{meta.Bounds.Width:F1} × {meta.Bounds.Height:F1} mm" });
        }

        LstProperties.ItemsSource = rows;
    }

    #endregion
}
