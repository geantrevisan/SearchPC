using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace SearchPC.App.Services;

/// <summary>Caixas de mensagem simples (o Avalonia não tem MessageBox nativo).</summary>
public static class Dialogs
{
    public static void Info(string text) => _ = Show(text, Symbol.Info, "OK", null);
    public static void Warning(string text) => _ = Show(text, Symbol.Warning, "OK", null);
    public static void Error(string text) => _ = Show(text, Symbol.ErrorCircle, "OK", null);

    /// <summary>Pergunta sim/não. Retorna true se o usuário confirmou.</summary>
    public static Task<bool> Confirm(string text, string yes = "Sim", string no = "Cancelar") => Show(text, Symbol.QuestionCircle, yes, no);

    private static async Task<bool> Show(string text, Symbol icon, string ok, string? cancel)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => Show(text, icon, ok, cancel));

        bool result = false;
        var win = new Window
        {
            Title = "SearchPC",
            SizeToContent = SizeToContent.WidthAndHeight,
            MaxWidth = 520,
            MinWidth = 340,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var okButton = new Button { Content = ok, Classes = { "accent" }, MinWidth = 96, IsDefault = true };
        okButton.Click += (_, _) => { result = true; win.Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(okButton);
        if (cancel != null)
        {
            var c = new Button { Content = cancel, MinWidth = 96, IsCancel = true };
            c.Click += (_, _) => win.Close();
            buttons.Children.Add(c);
        }

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(24, 22, 24, 18) };
        body.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 28, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 16, 0) });
        var msg = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(msg, 1);
        body.Children.Add(msg);

        var footer = new Border
        {
            Padding = new Thickness(24, 14),
            Child = buttons,
        };
        footer.Bind(Border.BackgroundProperty, footer.GetResourceObservable("Brush.CardBg"));
        win.Content = new DockPanel { Children = { WithDock(footer, Dock.Bottom), body } };
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };

        var owner = App.Current?.ActiveWindow;
        if (owner != null) await win.ShowDialog(owner);
        else
        {
            win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var tcs = new TaskCompletionSource();
            win.Closed += (_, _) => tcs.TrySetResult();
            win.Show();
            win.Activate();
            await tcs.Task;
        }
        return result;
    }

    private static Control WithDock(Control c, Dock d)
    {
        DockPanel.SetDock(c, d);
        return c;
    }
}

/// <summary>
/// Notificação no canto da tela (o ícone de bandeja do Avalonia não tem balões).
/// Some sozinha depois de alguns segundos; clicar executa a ação.
/// </summary>
public static class Toast
{
    private static Window? _current;

    public static void Show(string text, Action? onClick = null, bool warning = false)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _current?.Close();
            var win = new Window
            {
                WindowDecorations = WindowDecorations.None,
                ShowInTaskbar = false,
                Topmost = true,
                CanResize = false,
                Width = 360,
                SizeToContent = SizeToContent.Height,
                ShowActivated = false,
                TransparencyLevelHint = new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Mica, WindowTransparencyLevel.None },
                Background = Brushes.Transparent,
            };
            // vidro do sistema (Windows 11 / macOS): cantos arredondados e sombra vêm do sistema, como na pesquisa rápida
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            {
                win.WindowDecorations = WindowDecorations.BorderOnly;
                win.ExtendClientAreaToDecorationsHint = true;
                win.ExtendClientAreaTitleBarHeightHint = 0;
            }
            var close = new Button { Classes = { "subtle" }, Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 12 }, VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(6) };
            close.Click += (_, e) => { e.Handled = true; win.Close(); };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            grid.Children.Add(new Image
            {
                Source = new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(new Uri("avares://SearchPC/Assets/app.ico"))),
                Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0),
            });
            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = warning ? "SearchPC — atenção" : "SearchPC", FontWeight = FontWeight.SemiBold });
            texts.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), FontSize = 13 });
            Grid.SetColumn(texts, 1);
            Grid.SetColumn(close, 2);
            grid.Children.Add(texts);
            grid.Children.Add(close);

            var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(16, 14, 8, 16), Child = grid, Cursor = new Cursor(StandardCursorType.Hand) };
            card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("Brush.ControlStroke"));
            // translúcido quando o sistema entrega o vidro; sólido quando não há efeito (Linux, Windows 10…)
            IDisposable? bg = null;
            void UpdateCard()
            {
                var level = win.ActualTransparencyLevel;
                bool glass = level == WindowTransparencyLevel.AcrylicBlur || level == WindowTransparencyLevel.Mica || level == WindowTransparencyLevel.Blur;
                bg?.Dispose();
                bg = card.Bind(Border.BackgroundProperty, card.GetResourceObservable(glass ? "Brush.SpotTint" : "Brush.SpotSolid"));
                card.CornerRadius = glass ? default : new CornerRadius(8);
                card.BorderThickness = glass ? default : new Thickness(1);
            }
            UpdateCard();
            win.PropertyChanged += (_, e) => { if (e.Property == TopLevel.ActualTransparencyLevelProperty) UpdateCard(); };
            card.PointerPressed += (_, _) => { win.Close(); onClick?.Invoke(); };
            win.Content = card;

            var timer = DispatcherTimer.RunOnce(() => win.Close(), TimeSpan.FromSeconds(warning ? 9 : 6));
            win.Closed += (_, _) => { timer.Dispose(); if (_current == win) _current = null; };

            // Posiciona ANTES de mostrar (senão o Windows abre a janela no topo da tela e só depois ela
            // "pula" para o canto) e reposiciona quando a altura real é conhecida, mantendo o canto ancorado.
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            card.Measure(new Size(win.Width, double.PositiveInfinity));
            PlaceToast(win, card.DesiredSize.Height);
            win.Opened += (_, _) => PlaceToast(win, win.Bounds.Height);
            win.SizeChanged += (_, e) => PlaceToast(win, e.NewSize.Height);
            _current = win;
            win.Show();
        });
    }

    /// <summary>Canto inferior direito da área de trabalho (no macOS, superior direito, abaixo da barra de menus).</summary>
    private static void PlaceToast(Window win, double height)
    {
        var screen = win.Screens.Primary ?? win.Screens.All.FirstOrDefault();
        if (screen == null || height <= 0) return;
        var area = screen.WorkingArea;
        double scale = screen.Scaling;
        int w = (int)Math.Ceiling(win.Width * scale);
        int h = (int)Math.Ceiling(height * scale);
        int margin = (int)(16 * scale);
        int x = area.Right - w - margin;
        int y = OperatingSystem.IsMacOS() ? area.Y + margin : area.Bottom - h - margin;
        win.Position = new PixelPoint(x, y);
    }
}
