using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using MultiMail.Core;

namespace MultiMail.Lab;

internal sealed class DemoWindow : Window
{
    private readonly Sample sample;
    private readonly ComboBox account = new() { Width = 245, SelectedIndex = 0, MaxDropDownHeight = 320 };
    private readonly ComboBox folder = new() { ItemsSource = new[] { "Recibidos", "Archivados", "Papelera" }, SelectedIndex = 0, Width = 145 };
    private readonly TextBox search = new() { PlaceholderText = "Buscar asunto o remitente", Width = 240, MaxLength = 128 };
    private readonly CheckBox unread = new() { Content = "Sin leer" };
    private readonly ListBox list = new() { ItemTemplate = new FuncDataTemplate<Header>((h, _) => h is null ? null : Row(h)) };
    private readonly StackPanel reader = new() { Spacing = 14, Margin = new Thickness(24, 18) };
    private readonly TextBlock status = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Stack<Header?> cursors = new();
    private readonly Button previous, next;
    private Header? last;
    private string query = "";
    private Folder Current => (Folder)folder.SelectedIndex;

    public DemoWindow(Sample sample)
    {
        this.sample = sample;
        Title = "Bundle Mail · Laboratorio local";
        Width = 1090; Height = 700; MinWidth = 915; MinHeight = 510;
        account.ItemsSource = Enumerable.Range(1, sample.Accounts).Select(Sample.Address).Prepend($"Todas las cuentas ({sample.Accounts})").ToArray();
        account.SelectedIndex = 0;
        previous = ActionButton("Anteriores", () => { cursors.Pop(); LoadPage(); });
        next = ActionButton("Siguientes", () => { cursors.Push(last); LoadPage(); });
        var layout = new DockPanel();
        var heading = new Border
        {
            Background = Brush.Parse("#11343D"), Padding = new Thickness(22, 15),
            Child = Horizontal(22, Label("Bundle Mail", 22, true, Brushes.White),
                Label("DEMOSTRACIÓN   /   Datos ficticios · Sin conexión · Los cambios se descartan al cerrar", 14, false, Brushes.White))
        };
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);
        var filters = Horizontal(12, account, folder, search, ActionButton("Buscar", Search), unread);
        filters.Margin = new Thickness(18, 14);
        DockPanel.SetDock(filters, Dock.Top);
        layout.Children.Add(filters);
        var footer = Horizontal(10, previous, next, status);
        footer.Margin = new Thickness(18, 10);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("5*,6*") };
        columns.Children.Add(list);
        var detail = new ScrollViewer { Content = reader };
        Grid.SetColumn(detail, 1);
        columns.Children.Add(detail);
        layout.Children.Add(columns);
        Content = layout;
        list.SelectionChanged += (_, _) => Read(list.SelectedItem as Header);
        account.SelectionChanged += (_, _) => Reset();
        folder.SelectionChanged += (_, _) => Reset();
        unread.IsCheckedChanged += (_, _) => Reset();
        search.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Search(); };
        search.TextChanged += (_, _) => { if (string.IsNullOrEmpty(search.Text) && query.Length != 0) Search(); };
        Reset();
    }

    private static TextBlock Label(string text, double size, bool bold = false, IBrush? brush = null)
    {
        var label = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center };
        if (brush != null) label.Foreground = brush;
        return label;
    }

    private static StackPanel Horizontal(int spacing, params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    private static Button ActionButton(string title, Action action)
    {
        var button = new Button { Content = title };
        button.Click += (_, _) => action();
        return button;
    }

    private static Control Row(Header mail)
    {
        var date = DateTimeOffset.FromUnixTimeSeconds(mail.Received).ToLocalTime();
        return new StackPanel { Spacing = 3, Margin = new Thickness(5), Children =
        {
            Label((mail.Unread ? "●  " : "") + mail.Sender, 15, mail.Unread),
            Label(mail.Subject, 14, mail.Unread),
            Label($"{Sample.Address(mail.Key.Account)}    ·    {date:dd/MM HH:mm}", 12)
        }};
    }

    private void Read(Header? h)
    {
        reader.Children.Clear();
        if (h is null)
        {
            reader.Children.Add(Label("Seleccioná un correo para leerlo", 18, true));
            return;
        }
        reader.Children.Add(Label(h.Subject, 22, true));
        reader.Children.Add(Label($"De: {h.Sender}\nPara: {Sample.Address(h.Key.Account)}", 15));
        void Change(Folder target, bool isUnread)
        {
            sample.Data.Update(h.Key, target, isUnread);
            LoadPage();
        }
        var actions = new WrapPanel();
        actions.Children.Add(ActionButton(h.Unread ? "Marcar leído" : "Marcar sin leer", () => Change(Current, !h.Unread)));
        actions.Children.Add(Current == Folder.Inbox
            ? ActionButton("Archivar", () => Change(Folder.Archive, h.Unread))
            : ActionButton("A recibidos", () => Change(Folder.Inbox, h.Unread)));
        if (Current != Folder.Trash) actions.Children.Add(ActionButton("A papelera", () => Change(Folder.Trash, h.Unread)));
        foreach (var c in actions.Children) c.Margin = new Thickness(0, 0, 8, 6);
        reader.Children.Add(actions);
        reader.Children.Add(new Separator());
        reader.Children.Add(Label($"Hola,\n\nEste es un mensaje de ejemplo de {h.Sender}. Podés archivarlo, mandarlo a la papelera o cambiar su estado de lectura.\n\nPara recuperarlo, elegí la misma cuenta y abrí la carpeta de destino.", 16));
    }

    private void Search()
    {
        query = search.Text ?? "";
        Reset();
    }

    private void Reset()
    {
        cursors.Clear();
        cursors.Push(null);
        LoadPage();
    }

    private void LoadPage()
    {
        var filter = new Filter(Current, account.SelectedIndex > 0 ? account.SelectedIndex : null, query, unread.IsChecked == true);
        var rows = sample.Data.Page(filter, cursors.Peek(), 51);
        next.IsEnabled = rows.Count > 50;
        if (rows.Count > 50) rows.RemoveAt(50);
        previous.IsEnabled = cursors.Count > 1;
        last = rows.LastOrDefault();
        list.SelectedIndex = -1;
        list.ItemsSource = rows;
        if (rows.Count > 0) list.ScrollIntoView(0);
        Read(null);
        status.Text = rows.Count == 0 ? "Sin mensajes en esta página" : $"Página {cursors.Count}    ·    {rows.Count} mensajes en pantalla";
    }

    internal void CheckControls()
    {
        select(0);
        if (list.ItemCount != 50 || !next.IsEnabled || previous.IsEnabled) throw new Exception("Inicio");
        account.SelectedIndex = sample.Accounts;
        if (select(0).Key.Account != sample.Accounts) throw new Exception("Cuenta incorrecta");
        search.Text = $"{sample.Accounts:000}-500";
        Search();
        if (list.ItemCount != 1) throw new Exception("Filtro de asunto");
        var mail = select(0);
        var actions = (WrapPanel)reader.Children[2];
        ((Button)actions.Children[1]).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (list.ItemCount != 0) throw new Exception("Archivar");
        folder.SelectedIndex = (int)Folder.Archive;
        if (select(0) != mail) throw new Exception("Carpeta de destino");
        Console.WriteLine("Interfaz: selección, filtro, lectura y archivo correctos.");

        Header select(int index)
        {
            list.SelectedIndex = index;
            return list.SelectedItem as Header ?? throw new Exception("Selección vacía");
        }
    }
}
