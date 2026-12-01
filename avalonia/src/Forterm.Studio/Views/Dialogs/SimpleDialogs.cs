using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Forterm.Studio.Controls;

namespace Forterm.Studio.Views.Dialogs;

/// <summary>Small dialogs built in code (confirm, single-line prompt) with Studio's dialog chrome.</summary>
public sealed class SimpleDialog : Window
{
    bool accepted;
    readonly TextBox? input;

    SimpleDialog(string title, Control body, string confirmText, bool danger, TextBox? input)
    {
        this.input = input;
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.BorderOnly;
        this.Bind(BackgroundProperty, this.GetResourceObservable("St.Dialog"));

        var header = new Grid { Height = 40, Background = Brushes.Transparent, ColumnDefinitions = new ColumnDefinitions("40,*,40") };
        var titleText = new TextBlock { Text = title, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        titleText.Classes.Add("title");
        Grid.SetColumn(titleText, 1);
        var close = new Button { Content = new StrokeIcon { Data = IconGeometry("Icon.Close"), Width = 13, Height = 13 } };
        close.Classes.Add("flat");
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 2);
        header.Children.Add(titleText);
        header.Children.Add(close);
        header.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };

        var cancel = new Button { Content = "取消" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => Close();
        // Enter never confirms something that cannot be undone: the focus starts on "取消".
        var ok = new Button { Content = confirmText, IsDefault = !danger };
        ok.Classes.Add("primary");
        if (danger) ok.Bind(BackgroundProperty, this.GetResourceObservable("St.Danger"));
        ok.Click += (_, _) => { accepted = true; Close(); };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(16, 4, 16, 16) };
        footer.Children.Add(cancel);
        footer.Children.Add(ok);

        var section = new Border { Margin = new Thickness(16, 0, 16, 12), Padding = new Thickness(14), CornerRadius = new CornerRadius(6), Child = body };
        section.Bind(Border.BackgroundProperty, this.GetResourceObservable("St.DialogSection"));
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(footer);
        root.Children.Add(section);
        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Opened += (_, _) => Dispatcher.UIThread.Post(() => { if (input != null) { input.Focus(); input.SelectAll(); } else (danger ? cancel : ok).Focus(); });
    }

    static Avalonia.Media.Geometry? IconGeometry(string key) =>
        Application.Current!.TryGetResource(key, null, out var value) ? value as Avalonia.Media.Geometry : null;

    public static async Task<bool> ConfirmAsync(Window? owner, string title, string message, string confirmText, bool danger)
    {
        var dialog = new SimpleDialog(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, confirmText, danger, null);
        await DialogHost.ShowAsync(dialog, owner, CancellationToken.None);
        return dialog.accepted;
    }

    /// <summary>"上传文件夹": the way (compressed by default) and what becomes of the archive; null: cancelled.</summary>
    public static async Task<Services.FolderUploadChoice?> ChooseFolderUploadAsync(Window? owner, Services.FolderUploadQuestion q)
    {
        static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB" : bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes} B";
        string group = "way-" + Guid.NewGuid().ToString("N"), after = "after-" + Guid.NewGuid().ToString("N");
        RadioButton Choice(string groupName, string text, string detail, bool on, string? unavailable)
        {
            var content = new StackPanel { Spacing = 2 };
            content.Children.Add(new TextBlock { Text = text, FontSize = 13 });
            var hint = new TextBlock { Text = unavailable ?? detail, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
            hint.Classes.Add("dim");
            content.Children.Add(hint);
            var button = new RadioButton { GroupName = groupName, Content = content, IsChecked = on && unavailable == null, IsEnabled = unavailable == null, Margin = new Thickness(0, 2) };
            Avalonia.Automation.AutomationProperties.SetName(button, text);
            return button;
        }
        string archive = q.Name + ".tar.gz";
        var compressed = Choice(group, "压缩上传", $"在本机打包成 {archive}，作为一个文件上传到 {q.Directory}", true, null);
        var each = Choice(group, "逐个文件上传", $"不压缩，在 {q.Directory} 下建 {q.Name}/，按目录结构一个一个上传", false, null);
        var keep = Choice(after, "只上传压缩包，不解压", "需要时自己在终端里执行 tar -xzf " + archive + "；同名的文件夹已存在也可以上传", true, null);
        var terminal = Choice(after, "上传后在终端里解压", "在这个会话的终端里输入 tar 解压并删除压缩包的命令，执行前再确认一次", false, q.NoTerminal);
        var server = Choice(after, "上传后在服务器上自动解压", "用独立的命令通道执行 tar 解压并删除压缩包，不经过终端；有的堡垒机执行命令会断开整个连接", false, q.NoServer);
        var afterPanel = new StackPanel { Spacing = 2, Margin = new Thickness(22, 0, 0, 0) };
        foreach (var b in new[] { keep, terminal, server }) afterPanel.Children.Add(b);
        compressed.IsCheckedChanged += (_, _) => afterPanel.IsEnabled = compressed.IsChecked == true;
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock { Text = $"上传“{q.Name}”到 {q.Directory}：{q.Files} 个文件（{Size(q.Bytes)}）、{q.Directories} 个子目录。" + (q.SkippedLinks > 0 ? $"\n跳过 {q.SkippedLinks} 个符号链接（不跟随）。" : ""), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        if (q.Bytes >= 1L << 30)
        {
            var large = new TextBlock { Text = $"文件夹较大：压缩包要先在本机临时目录里打包（需要约 {Size(q.Bytes)} 的空间），再作为一个文件上传，一次传输最长 30 分钟。网络较慢时请选逐个文件上传。", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            large.Classes.Add("dim");
            body.Children.Add(large);
        }
        body.Children.Add(compressed);
        body.Children.Add(afterPanel);
        body.Children.Add(each);
        var note = new TextBlock { Text = "中途失败或取消时，已上传的部分保留在远程；不会覆盖远程已有的同名压缩包，也不会解压或逐个上传到已有的同名文件夹里。", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        note.Classes.Add("dim");
        body.Children.Add(note);
        var dialog = new SimpleDialog("上传文件夹", body, "上传", false, null) { Width = 480 };
        await DialogHost.ShowAsync(dialog, owner, CancellationToken.None);
        if (!dialog.accepted) return null;
        if (each.IsChecked == true) return new(Services.FolderUploadWay.FileByFile, Services.ArchiveAfter.Keep);
        return new(Services.FolderUploadWay.Compressed, terminal.IsChecked == true ? Services.ArchiveAfter.Terminal : server.IsChecked == true ? Services.ArchiveAfter.Server : Services.ArchiveAfter.Keep);
    }

    public static async Task<string?> PromptAsync(Window? owner, string title, string label, string initial)
    {
        var box = new TextBox { Text = initial, MaxLength = 255 };
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock { Text = label, FontSize = 12.5 });
        body.Children.Add(box);
        var dialog = new SimpleDialog(title, body, "确定", false, box);
        await DialogHost.ShowAsync(dialog, owner, CancellationToken.None);
        return dialog.accepted ? box.Text?.Trim() : null;
    }
}
