using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SearchPC.App.Services;
using SearchPC.Core;

namespace SearchPC.App.Views;

/// <summary>Base das janelas de diálogo no tema do app (barra de título clara/escura, cantos arredondados).</summary>
public abstract class ThemedDialog : Window
{
    protected ThemedDialog()
    {
        SetResourceReference(BackgroundProperty, "Brush.WindowBg");
        SetResourceReference(ForegroundProperty, "Brush.TextPrimary");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/app.ico")); } catch { }
        SourceInitialized += (_, _) => WindowEffects.Apply(this, BackdropKind.Solid, ThemeManager.IsDark);
    }

    protected static Border NotesCard(string markdown)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 14, 10, 6),
            Child = MarkdownView.Create(markdown),
        };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.CardBg");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.CardStroke");
        return card;
    }

    protected static TextBlock Caption(string text)
    {
        var t = new TextBlock { Text = text, Margin = new Thickness(0, 4, 0, 14), TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        return t;
    }

    protected static Button AccentButton(string text)
    {
        var b = new Button { Content = text, Padding = new Thickness(18, 7, 18, 7), IsDefault = true };
        if (Application.Current.TryFindResource("AccentButton") is Style s) b.Style = s;
        return b;
    }

    protected static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Abrir " + url, ex); }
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

        var title = new TextBlock { Text = $"SearchPC {info.VersionText} está disponível", FontSize = 20, FontWeight = FontWeights.SemiBold };
        var subtitle = Caption($"Você está usando a versão {UpdateService.Format(UpdateService.CurrentVersion)}." +
                               (info.AssetUrl == null ? " Esta versão precisa ser baixada pela página de releases." : ""));
        var notes = NotesCard(string.IsNullOrWhiteSpace(info.Notes) ? "(sem notas para esta versão)" : info.Notes);

        _progress = new ProgressBar { Height = 4, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 14, 0, 0), Visibility = Visibility.Collapsed };
        _status = new TextBlock { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");

        _install = AccentButton(info.AssetUrl != null ? "Atualizar agora" : "Abrir página da versão");
        _skip = new Button { Content = "Pular esta versão", Margin = new Thickness(0, 0, 8, 0) };
        var later = new Button { Content = "Depois", Margin = new Thickness(0, 0, 8, 0), IsCancel = true };

        _install.Click += (_, _) => Install();
        _skip.Click += (_, _) => { Skipped = true; Close(); };
        later.Click += (_, _) => Close();
        Closing += (_, _) => { if (_cts is { IsCancellationRequested: false }) _cts.Cancel(); };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(_skip);
        buttons.Children.Add(later);
        buttons.Children.Add(_install);

        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 20) };
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(subtitle, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(_status, Dock.Bottom);
        DockPanel.SetDock(_progress, Dock.Bottom);
        root.Children.Add(title);
        root.Children.Add(subtitle);
        root.Children.Add(buttons);
        root.Children.Add(_status);
        root.Children.Add(_progress);
        root.Children.Add(notes);
        Content = root;
    }

    private async void Install()
    {
        if (_info.AssetUrl == null)
        {
            OpenUrl(_info.PageUrl);
            Close();
            return;
        }

        _install.IsEnabled = false;
        _skip.IsEnabled = false;
        _progress.Visibility = Visibility.Visible;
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
            _progress.Visibility = Visibility.Collapsed;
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
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var subtitle = Caption(justUpdated ? "Veja o que mudou." : $"Você está usando a versão {version}.");
        string body = ReleaseNotes.Body;
        var notes = NotesCard(body.Length > 0 ? body : "As notas desta versão não estão disponíveis.");

        var all = new Button { Content = "Todas as versões no GitHub" };
        all.Click += (_, _) => OpenUrl(UpdateService.ReleasesPage);
        var close = AccentButton("Fechar");
        close.IsCancel = true;
        close.Margin = new Thickness(8, 0, 0, 0);
        close.Click += (_, _) => Close();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(all);
        buttons.Children.Add(close);

        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 20) };
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(subtitle, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(title);
        root.Children.Add(subtitle);
        root.Children.Add(buttons);
        root.Children.Add(notes);
        Content = root;
    }
}
