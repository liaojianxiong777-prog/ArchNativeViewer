using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using ArchNativeViewer.Core.Models;
using ArchNativeViewer.Core.Rendering;

namespace ArchNativeViewer.App.ViewModels;

public enum ViewerToolMode
{
    SelectPan = 0,
    ZoomBox = 1,
    MeasureDistance = 2,
    MeasureArea = 3
}

public sealed class LayerItemVm : INotifyPropertyChanged
{
    private readonly CadLayerInfo _model;
    private readonly Action _onChanged;

    public LayerItemVm(CadLayerInfo model, Action onChanged)
    {
        _model = model;
        _onChanged = onChanged;
        uint argb = model.Color.Resolve(true);
        ColorBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF)));
        ColorBrush.Freeze();
    }

    public int Index => _model.Index;
    public string Name => _model.Name;
    public int PrimitiveCount => _model.PrimitiveCount;
    public SolidColorBrush ColorBrush { get; }

    public bool IsVisible
    {
        get => _model.IsVisible;
        set
        {
            if (_model.IsVisible == value) return;
            _model.IsVisible = value;
            OnPropertyChanged();
            _onChanged();
        }
    }

    public void SetVisibleSilent(bool visible)
    {
        if (_model.IsVisible == visible) return;
        _model.IsVisible = visible;
        OnPropertyChanged(nameof(IsVisible));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PropertyRowVm
{
    public required string Key { get; init; }
    public required string Value { get; init; }
}

public sealed class DocumentTabState
{
    public required string FilePath { get; init; }
    public required string Title { get; init; }
    public required CadSceneDocument Document { get; init; }
    public int ActiveLayoutIndex { get; set; }
    public CadCamera Camera { get; } = new();
    public bool CameraInitialized { get; set; }
    public int SelectedEntityId { get; set; } = -1;
    public List<CadTextItem> LastSearchHits { get; } = new();
    public int LastSearchIndex { get; set; } = -1;

    public CadLayoutScene ActiveLayout =>
        Document.Layouts.Count > ActiveLayoutIndex ? Document.Layouts[ActiveLayoutIndex] : Document.Layouts[0];
}
