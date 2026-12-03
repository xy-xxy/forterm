using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>Studio 0.4.0-alpha.26.</summary>
public sealed class Alpha26Tests
{
    /// <summary>The library's header has "导入" and "导出全部" and no "堡垒机账户" (user 2026-12-02: that button removed);
    /// accounts are managed in the "堡垒机" tab, whose own button opens the same window.</summary>
    [AvaloniaFact]
    public void BastionAccountsAreManagedInTheirTabOnly()
    {
        using var h = new StudioHarness();
        var window = new MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        List<Button> Shown() => window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        string?[] Names() => Shown().Select(b => AutomationProperties.GetName(b)).ToArray();
        try
        {
            Settle();
            Assert.Contains("导入连接", Names());
            Assert.Contains("导出全部连接", Names());
            Assert.DoesNotContain("堡垒机账户", Names());
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "堡垒机账户" && t.IsEffectivelyVisible);

            h.Model.Home.ShowBastions();
            Settle();
            Assert.DoesNotContain("堡垒机账户", Names());
            var manage = Shown().Single(b => AutomationProperties.GetName(b) == "管理堡垒机账户");
            Assert.Same(h.Model.Home.AccountsCommand, manage.Command);
            Assert.Contains(Shown(), b => AutomationProperties.GetName(b) is "添加堡垒机账户" or "添加堡垒机账户（空状态）");
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "library-header.png"));
        }
        finally { window.Close(); }
    }
}
