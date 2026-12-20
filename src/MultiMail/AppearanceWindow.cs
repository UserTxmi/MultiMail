using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static MultiMail.Views;

namespace MultiMail;

internal sealed class AppearanceWindow : Window
{
    private readonly Border[] choices = new Border[Appearance.CoverCount];
    private readonly TextBox alias = new() { MaxLength = 48, PlaceholderText = "Ej.: Trabajo", PlaceholderForeground = Muted };
    private readonly CheckBox favorite = new() { Content = "Mostrar primero en Cuentas" };
    private int selected;

    public AppearanceWindow(Account account, Appearance style)
    {
        Title = "Personalizar cuenta"; Icon = AppIcon; Background = Surface;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 574; Height = 582; MinWidth = 420; MinHeight = 380;
        var covers = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        for (int i = 0; i < choices.Length; i++)
        {
            var id = i;
            var image = Frame(Picture($"cover{id}.jpg", Stretch.UniformToFill), Field, default);
            image.BorderThickness = new Thickness(2);
            choices[i] = image;
            var button = Button("", () => SelectCover(id));
            button.Width = 122; button.Height = 70; button.Padding = default;
            button.BorderThickness = default; button.Content = image;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Stretch;
            AutomationProperties.SetName(button, $"Portada {id + 1}");
            covers.Children.Add(button);
        }
        void Apply(Appearance value)
        {
            alias.Text = value.Alias; favorite.IsChecked = value.Favorite; SelectCover(value.Cover);
        }
        Apply(style);
        var warning = Tone("El alias contiene caracteres no admitidos.", Warning);
        warning.IsVisible = false;
        var save = ActionButton("Guardar", EditPath, () =>
        {
            var result = new Appearance(alias.Text?.Trim() ?? "", selected, favorite.IsChecked == true);
            if (result.Valid()) Close(result);
            else warning.IsVisible = true;
        }, true);
        var cancel = Button("Cancelar", Close); cancel.IsCancel = true;
        var reset = Button("Restablecer", () => Apply(Appearance.Default(account.Id)));
        var actions = Columns("Auto,*,Auto", reset, new Border(), Row(cancel, save));
        Content = new ScrollViewer { Background = Surface, Content = new StackPanel { Margin = new Thickness(24), Spacing = 11, Children =
        {
            Label(Title, 21, true), Tone(account.Display, Muted), Label("Alias local", 13, true), alias,
            Row(Glyph(StarPath, Lime), favorite), Label("Portada", 13, true), covers, warning, actions
        } } };
    }

    private void SelectCover(int id)
    {
        selected = id;
        for (int i = 0; i < choices.Length; i++) choices[i].BorderBrush = i == id ? Lime : Stroke;
    }
}

internal sealed partial class MainWindow
{
    private async Task CustomizeAsync(Account a)
    {
        if (managing) return;
        managing = true;
        try
        {
            var dialog = new AppearanceWindow(a, preferences.For(a));
            if (await dialog.ShowDialog<Appearance?>(this) is { } result) ApplyAppearance(a, result);
        }
        finally { managing = false; }
    }

    private void ApplyAppearance(Account a, Appearance result)
    {
        if (!Items.Contains(a) || !result.Valid()) return;
        preferences.Styles[a.Id] = result;
        placeholderAccount = null;
        if (!WithAlias(a, a.Display).Contains(findAccount.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
            findAccount.Clear();
        SetAccounts(InboxFilter?.Id);
        SavePreferences();
    }
}
