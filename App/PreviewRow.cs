using System.ComponentModel;
using Servitor.Core;

namespace Servitor;

public sealed partial class PreviewRow(Change change) : INotifyPropertyChanged
{
    public Change Change { get; } = change;
    public bool CanSelect => Change.State != FileState.Matching;
    public string InstallPath => Change.BlockingInstallPath ?? Change.Path;
    public string Label => Selected || Change.OptionalExtra ? Change.PreviewText(Selected) :
        $"{(Change.RequiredRemoval ? "Keep blocking path" : "Skip")} → {Change.Path}";
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Selected
    {
        get;
        set
        {
            if (!CanSelect || field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }
    } = change.State != FileState.Matching && !change.OptionalExtra;
}
