using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SearchPC.App.Controls;
using SearchPC.App.Platform;
using SearchPC.App.Services;

namespace SearchPC.App.Views;

/// <summary>Base das janelas de diálogo no tema do app.</summary>
public abstract class ThemedDialog : Window
{
    protected ThemedDialog()
    {
        this.BindResource(BackgroundProperty, "Brush.WindowBg");
        this.BindResource(ForegroundProperty, "Brush.TextPrimary");
        FontSize = 13;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://SearchPC/Assets/app.ico"))); } catch { }
    }

    protected static Border NotesCard(string markdown) => new Border
    {
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(18, 14, 6, 6),
        Child = MarkdownView.Create(markdown),
    }.BindResource(Border.BackgroundProperty, "Brush.CardBg").BindResource(Border.BorderBrushProperty, "Brush.CardStroke");

    protected static TextBlock Caption(string text) =>
        new TextBlock { Text = text, Margin = new Thickness(0, 4, 0, 14), TextWrapping = TextWrapping.Wrap }
            .BindResource(TextBlock.ForegroundProperty, "Brush.TextSecondary");

    protected static Button AccentButton(string text) =>
        new() { Content = text, Padding = new Thickness(18, 7), IsDefault = true, Classes = { "accent" } };

    protected static DockPanel Layout(Control title, Control subtitle, Control buttons, Control body, params Control[] bottom)
    {
        var root = new DockPanel { Margin = new Thickness(24, 20) };
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(subtitle, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(title);
        root.Children.Add(subtitle);
        root.Children.Add(buttons);
        foreach (var b in bottom)
        {
            DockPanel.SetDock(b, Dock.Bottom);
            root.Children.Add(b);
        }
        root.Children.Add(body);
        return root;
    }

    protected static StackPanel ButtonRow(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Spacing = 8 };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }
}

/// <summary>"Nova versão disponível": notas da versão, progresso do download e instalação.</summary>
public sealed class UpdateWindow : ThemedDialog
{
    private readonly UpdateInfo _info;
    private readonly Action _exitForInstall;
    private readonly TextBlock _status;
    private readonly ProgressBar _progress;
    private readonly Button _install;
    private readonly Button _skip;
    private CancellationTokenSource? _cts;

    /// <summary>O usuário escolheu "Pular esta versão".</summary>
    public bool Skipped { get; private set; }

    public UpdateWindow(UpdateInfo info, Action exitForInstall)
    {
        _info = info;
        _exitForInstall = exitForInstall;

        Title = "Atualização do SearchPC";
        Width = 580;
        Height = 500;
        MinWidth = 420;
        MinHeight = 320;
        Topmost = true;

        var title = new TextBlock { Text = $"SearchPC {info.VersionText} está disponível", FontSize = 20, FontWeight = FontWeight.SemiBold };
        var subtitle = Caption($"Você está usando a versão {UpdateService.Format(UpdateService.CurrentVersion)}." +
                               (info.AssetUrl == null ? " Esta versão é baixada pela página de releases." : ""));
        var notes = NotesCard(string.IsNullOrWhiteSpace(info.Notes) ? "(sem notas para esta versão)" : info.Notes);

        _progress = new ProgressBar { Height = 4, MinHeight = 4, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 14, 0, 0), IsVisible = false };
        _status = new TextBlock { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap }.BindResource(TextBlock.ForegroundProperty, "Brush.TextSecondary");

        _install = AccentButton(info.AssetUrl != null ? "Atualizar agora" : "Abrir página da versão");
        _skip = new Button { Content = "Pular esta versão" };
        var later = new Button { Content = "Depois", IsCancel = true };

        _install.Click += (_, _) => Install();
        _skip.Click += (_, _) => { Skipped = true; Close(); };
        later.Click += (_, _) => Close();
        Closing += (_, _) => { if (_cts is { IsCancellationRequested: false }) _cts.Cancel(); };

        Content = Layout(title, subtitle, ButtonRow(_skip, later, _install), notes, _status, _progress);
    }

    private async void Install()
    {
        if (_info.AssetUrl == null)
        {
            ShellActions.OpenUrl(_info.PageUrl);
            Close();
            return;
        }

        _install.IsEnabled = false;
        _skip.IsEnabled = false;
        _progress.IsVisible = true;
        _progress.IsIndeterminate = _info.AssetSize <= 0;
        _status.Text = "Baixando…";
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<double>(p =>
            {
                _progress.IsIndeterminate = false;
                _progress.Value = p;
                _status.Text = _info.AssetSize > 0
                    ? $"Baixando… {p * _info.AssetSize / 1048576.0:0.0} de {_info.AssetSize / 1048576.0:0.0} MB"
                    : $"Baixando… {p:P0}";
            });
            string file = await UpdateService.DownloadAsync(_info, progress, _cts.Token);

            _status.Text = _info.IsInstaller
                ? "Abrindo o instalador… o SearchPC será reaberto ao final."
                : "Aplicando… o SearchPC será reaberto em instantes.";
            UpdateService.StartInstall(_info, file);
            Log.Info($"Atualização para {_info.VersionText} iniciada ({_info.AssetName}).");
            _cts = null;
            Close();
            _exitForInstall();
        }
        catch (OperationCanceledException)
        {
            // janela fechada durante o download
        }
        catch (Exception ex)
        {
            Log.Error("Atualização", ex);
            _status.Text = "Não foi possível atualizar: " + ex.Message;
            _progress.IsVisible = false;
            _install.IsEnabled = true;
            _skip.IsEnabled = true;
        }
    }
}

/// <summary>"Novidades": notas embutidas no app (CHANGELOG.md), da versão mais nova para a mais antiga.</summary>
public sealed class WhatsNewWindow : ThemedDialog
{
    public WhatsNewWindow(bool justUpdated)
    {
        string version = UpdateService.Format(UpdateService.CurrentVersion);
        Title = "Novidades do SearchPC";
        Width = 660;
        Height = 660;
        MinWidth = 420;
        MinHeight = 360;

        var title = new TextBlock
        {
            Text = justUpdated ? $"O SearchPC foi atualizado para a versão {version}" : "Novidades",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var subtitle = Caption(justUpdated ? "Veja o que mudou." : $"Você está usando a versão {version}.");
        string body = ReleaseNotes.Body;
        var notes = NotesCard(body.Length > 0 ? body : "As notas desta versão não estão disponíveis.");

        var all = new Button { Content = "Todas as versões no GitHub" };
        all.Click += (_, _) => ShellActions.OpenUrl(UpdateService.ReleasesPage);
        var close = AccentButton("Fechar");
        close.IsCancel = true;
        close.Click += (_, _) => Close();

        Content = Layout(title, subtitle, ButtonRow(all, close), notes);
    }
}
