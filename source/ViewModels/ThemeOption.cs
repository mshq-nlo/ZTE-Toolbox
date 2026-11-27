namespace ZteToolbox.ViewModels;

public sealed class ThemeOption : ObservableObject
{
    private string _name = "";

    public ThemeOption(string code, string name)
    {
        Code = code;
        _name = name;
    }

    public string Code { get; }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            OnPropertyChanged();
        }
    }

    public override string ToString() => Name;
}
