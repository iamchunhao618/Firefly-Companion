using CommunityToolkit.Mvvm.ComponentModel;

namespace Firefly.Companion;

public sealed class CompanionMessageViewModel : ObservableObject
{
    public string RoleLabel { get; }

    private string _content;

    public string Content
    {
        get => _content;
        set => SetProperty(ref _content, value);
    }

    public CompanionMessageViewModel(string roleLabel, string content)
    {
        RoleLabel = roleLabel;
        _content = content;
    }

    public void Append(string value) => Content += value;
}
