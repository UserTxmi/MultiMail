using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Automation;
using MultiMail.OAuth;

namespace MultiMail;

internal static class Views
{
    public static readonly SolidColorBrush Lime = new(Color.Parse("#C5F86A"));
    public static readonly IBrush Ink = Brush.Parse("#151C12"), Muted = Brush.Parse("#A6B1BF"),
        Surface = Brush.Parse("#1C2026"), Bar = Brush.Parse("#171B21"), PanelFill = Brush.Parse("#252B33"),
        Stroke = Brush.Parse("#363D46"), Field = Brush.Parse("#11151B"), Warning = Brush.Parse("#FFC18F");

    // Controls own the live bitmaps. A shared cache must not pin full-size art
    // after the last reader, gallery card or appearance dialog has released it.
    private static readonly Dictionary<(string Name, int Width), WeakReference<Bitmap>> Images = new();
    private static Stream Resource(string name) => AssetLoader.Open(new Uri($"avares://BundleMail/Assets/{name}"));
    public static WindowIcon AppIcon { get; } = LoadIcon();
    private static WindowIcon LoadIcon()
    {
        using var stream = Resource("carbon-icon.png");
        return new WindowIcon(stream);
    }

    private static Bitmap Artwork(string name, int decodeWidth = 0)
    {
        var key = (name, decodeWidth);
        if (Images.TryGetValue(key, out var cached) && cached.TryGetTarget(out var bitmap)) return bitmap;
        using var stream = Resource(name);
        bitmap = decodeWidth == 0 ? new Bitmap(stream)
            : Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.HighQuality);
        Images[key] = new(bitmap);
        return bitmap;
    }

    public static Image Picture(string name, Stretch stretch = Stretch.Uniform) =>
        new() { Source = Artwork(name), Stretch = stretch };

    // Only used in cells with an externally assigned size. The full image is
    // still available for large tiles and HiDPI; never upscale a thumbnail.
    public sealed class CoverThumbnail : Image
    {
        private static readonly Size CoverAspect = new(20, 11);
        private readonly string name;
        private int tier = -1;
        private TopLevel? root;
        private bool sharedTile;
        public bool SharedTile
        {
            get => sharedTile;
            set { if (sharedTile != value) { sharedTile = value; InvalidateArrange(); } }
        }

        public CoverThumbnail(string name)
        {
            this.name = name;
            Stretch = Stretch.UniformToFill;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            root = TopLevel.GetTopLevel(this);
            if (root != null) root.ScalingChanged += ScalingChanged;
            InvalidateArrange();
        }

        private void ScalingChanged(object? sender, EventArgs e) => InvalidateArrange();

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            if (root != null) root.ScalingChanged -= ScalingChanged;
            root = null;
            // A filtered card or recycled row must not hold decoded artwork.
            Source = null;
            tier = -1;
            base.OnDetachedFromVisualTree(e);
        }

        protected override Size MeasureOverride(Size available) =>
            Stretch.UniformToFill.CalculateSize(available, CoverAspect);

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = Stretch.UniformToFill.CalculateSize(finalSize, CoverAspect);
            double pixels = size.Width * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
            // For a one-off large card the original JPEG can stay lazy. Reuse
            // a smaller decoded surface when several cards share that design.
            int width = pixels <= 80 ? 80 : pixels <= 160 ? 160 : SharedTile && pixels <= 320 ? 320 : 0;
            if (tier != width)
            {
                Source = Artwork(name, width);
                tier = width;
            }
            return size;
        }
    }

    public const string StarPath = "M12 2L15 9L22 9L16.5 14L18.5 21L12 17L5.5 21L7.5 14L2 9L9 9Z";
    public const string EditPath = "M4 15L16 3L21 8L9 20L3 21Z M13 6L18 11";
    public const string InboxPath = "M3 14L6 5H18L21 14V20H3Z M3 14H8L10 17H14L16 14H21";
    public const string MailPath = "M3 5H21V19H3Z M3 6L12 13L21 6";
    public const string GridPath = "M3 3H10V10H3Z M14 3H21V10H14Z M3 14H10V21H3Z M14 14H21V21H14Z";
    public const string SearchPath = "M16 16L21 21 M18 10.5A7.5 7.5 0 1 1 3 10.5A7.5 7.5 0 1 1 18 10.5Z";
    public const string RefreshPath = "M20 10A8 8 0 1 0 19 16 M20 4V10H14";
    public const string AddPath = "M12 4V20 M4 12H20";
    public const string LockPath = "M5 10H19V21H5Z M8 10V7A4 4 0 1 1 16 7V10 M12 14V17";
    public const string ClockPath = "M21 12A9 9 0 1 1 3 12A9 9 0 1 1 21 12Z M12 7V12L15 14";
    public const string SortPath = "M3 5H15 M3 11H12 M3 17H8 M18 7V20 M14 16L18 20L22 16";
    public const string ClosePath = "M5 5L19 19 M5 19L19 5";

    public static Viewbox Glyph(string path, IBrush? color = null, int size = 18) => new()
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
        Child = new Avalonia.Controls.Shapes.Path { Width = 24, Height = 24, Data = Geometry.Parse(path),
            Stroke = color ?? Muted, StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round }
    };

    public static Grid Columns(string widths, params Control[] controls)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths) };
        for (int i = 0; i < controls.Length; i++) { Grid.SetColumn(controls[i], i); grid.Children.Add(controls[i]); }
        return grid;
    }

    public static Border Frame(Control content, IBrush background, Thickness padding, int radius = 5) => new()
    {
        Child = content, Background = background, BorderBrush = Stroke, BorderThickness = new Thickness(1),
        Padding = padding, CornerRadius = new CornerRadius(radius), ClipToBounds = true
    };

    public static TextBlock Tone(string text, IBrush brush, double size = 13, bool bold = false)
    {
        var label = Label(text, size, bold); label.Foreground = brush; return label;
    }

    public static TextBlock Single(string text, double size = 13, bool bold = false, IBrush? color = null)
    {
        var label = Tone(text, color ?? Brushes.White, size, bold);
        label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis;
        return label;
    }

    public static Border Dot(IBrush color) => new Border { Background = color, CornerRadius = new CornerRadius(5),
        Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };

    public static Button ActionButton(string text, string path, Action action, bool primary = false)
    {
        var button = Button(text, action);
        var color = primary ? Ink : Brushes.White;
        button.Content = Row(Glyph(path, color, 16), Tone(text, color, 13, true));
        AutomationProperties.SetName(button, text);
        if (primary) button.Classes.Add("accent");
        return button;
    }

    public static TextBox SearchBox(string hint)
    {
        var box = new TextBox { PlaceholderText = hint, PlaceholderForeground = Muted, MaxLength = 100, Background = Field,
            InnerLeftContent = new Border { Child = Glyph(SearchPath, Muted, 16), Margin = new Thickness(10, 0, 0, 0) } };
        AutomationProperties.SetName(box, hint);
        return box;
    }

    public static TextBlock Label(string text, double size = 14, bool bold = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center
    };

    public static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    public static Button Button(string text, Action action)
    {
        var button = new Button { Content = text, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(12, 7), FontSize = 13 };
        button.Click += (_, _) => action();
        return button;
    }

    public static string Error(Exception error) => error switch
    {
        OAuthException { Reason: OAuthError.Configuration } => "Revisá el registro de la aplicación y oauth.local.json en el perfil local.",
        OAuthException { Reason: OAuthError.WrongAccount } => "Elegiste otra cuenta. Volvé a autorizar con la dirección original.",
        OAuthException { Reason: OAuthError.Duplicate } => "Esta cuenta ya está vinculada. Podés volver a autorizarla desde Cuentas.",
        OAuthException { Reason: OAuthError.Denied } => "No se autorizó el acceso de lectura a la cuenta.",
        OAuthException { Reason: OAuthError.Relink } => "Volvé a autorizar esta cuenta desde Cuentas.",
        OAuthException { Reason: OAuthError.InvalidResponse } => "El proveedor devolvió una respuesta no válida.",
        OAuthException { RetryAfter: not null } => "El proveedor pidió esperar antes de volver a consultar.",
        OAuthException => "No se pudo completar el acceso. Revisá el navegador y la conexión.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "El proveedor limitó temporalmente las consultas.",
        Core.Gmail.GmailReadException { StatusCode: System.Net.HttpStatusCode.NotFound } => "Gmail no encontró el mensaje. Actualizá la bandeja.",
        Core.Gmail.GmailReadException { StatusCode: System.Net.HttpStatusCode.Forbidden } => "Gmail rechazó la consulta (403). Revisá los permisos y los límites del servicio.",
        // Only the sealed Gmail adapter's fixed, redacted diagnostics may reach the UI.
        Core.Gmail.GmailReadException gmail => gmail.Message,
        HttpRequestException => "No se pudo consultar el correo. Revisá tu conexión y los permisos de la cuenta.",
        VaultException => "Verificá que el llavero de Linux esté desbloqueado y que estén instalados secret-tool y gdbus.",
        MailKit.Security.AuthenticationException => "El servidor rechazó el acceso. Verificá el usuario y la contraseña de aplicación.",
        MailKit.Security.SslHandshakeException or System.Security.Authentication.AuthenticationException =>
            "No se pudo validar la conexión TLS. Verificá el servidor, puerto y certificado.",
        InvalidDataException => "El mensaje cambió o no se pudo leer de forma segura. Actualizá la bandeja.",
        OperationCanceledException => "Se agotó el tiempo de conexión.",
        System.Net.Sockets.SocketException or IOException => "Falló la conexión o el acceso a los datos locales.",
        _ => "No se pudo completar la operación. Revisá la configuración del servidor IMAP."
    };
}
