using System.ComponentModel;
using Microsoft.UI.Xaml;
using Servitor.Core;

namespace Servitor;

public sealed partial class PreviewRow(Change change) : INotifyPropertyChanged
{
    public Change Change { get; } = change;
    public bool Optional => Change.Extra && !Change.RequiredRemoval;
    public Visibility CheckBoxVisibility => Optional ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TextVisibility => Optional ? Visibility.Collapsed : Visibility.Visible;
    public string Label => Change.PreviewText(Selected);
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Selected
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }
    }
}
