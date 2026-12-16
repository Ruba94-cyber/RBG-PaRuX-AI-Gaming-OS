using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRevisionDialogContractTests
{
    [Fact]
    public void Cached_chat_collapse_irrevocably_retires_the_printable_source_scope()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string main = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/MainWindow.xaml.cs"));
        Assert.Contains("chatPage.Visibility = Visibility.Collapsed", main);
        Assert.Contains("if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root", view);
        Assert.Contains("view.RegisterPropertyChangedCallback(VisibilityProperty", view);
        Assert.Contains("if (view.Visibility != Visibility.Visible) Revoke();", view);
        Assert.Contains("!Token.IsCancellationRequested && _view.IsLoaded", view);
        Assert.Contains("_view.Visibility == Visibility.Visible && ReferenceEquals(_view.XamlRoot, Root)", view);
        Assert.Contains("_view.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallback);", view);
    }

    [Fact]
    public void The_contextual_editor_validates_before_dismissing_and_dispatches_only_the_clicked_text()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableRevision.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("input.TextChanged += (_, _) => RefreshValidation();", view);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = valid;", view);
        int click = view.IndexOf("dialog.PrimaryButtonClick +=", StringComparison.Ordinal);
        int show = view.IndexOf("await scope.ShowAsync(dialog)", StringComparison.Ordinal);
        Assert.True(click >= 0 && click < show);
        string gate = view[click..show];
        Assert.Contains("!scope.IsCurrent() || !Supported(proposed)", gate);
        Assert.Contains("args.Cancel = true;", gate);
        Assert.Contains("instruction = proposed;", gate);
        Assert.Contains("instruction is null || !scope.IsCurrent()", view);
    }
}
