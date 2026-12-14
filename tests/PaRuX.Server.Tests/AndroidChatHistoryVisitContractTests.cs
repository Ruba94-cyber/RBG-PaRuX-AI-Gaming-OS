using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AndroidChatHistoryVisitContractTests
{
    [Fact]
    public void The_history_sheet_and_queued_operations_keep_the_exact_ordinary_visit()
    {
        string screen = Read("ChatScreen.kt");
        string vm = Read("ChatViewModel.kt");
        Assert.Contains("var showHistory by remember(localCore, state.sharedRoutingVisit)", screen, StringComparison.Ordinal);
        Assert.Contains("viewModel.renameConversation(id, title, sharedRoutingScope)", screen, StringComparison.Ordinal);
        Assert.Contains("viewModel.deleteConversation(id, sharedRoutingScope)", screen, StringComparison.Ordinal);
        Assert.Contains("viewModel.openConversation(id, sharedRoutingScope)", screen, StringComparison.Ordinal);
        string rename = Between(vm, "internal fun renameConversation(", "internal fun deleteConversation(");
        string delete = Between(vm, "internal fun deleteConversation(", "private fun beginHistoryMutation(");
        string open = Between(vm, "internal fun openConversation(", "private suspend fun restoreMediaHistory(");
        string list = Between(vm, "fun refreshConversationList()", "fun refreshProjects()");
        foreach (string operation in new[] { rename, delete, open })
        {
            Assert.Contains("if (!scope.isCurrent()) return", operation, StringComparison.Ordinal);
            Assert.Contains("fun canApply() = scope.isCurrent()", operation, StringComparison.Ordinal);
            Assert.Contains("historyPersistence.afterPendingWrites", operation, StringComparison.Ordinal);
        }
        Assert.Contains("if (!canApply() || _state.value.isStreaming) return@afterPendingWrites\n                    client.api.saveConversation", rename, StringComparison.Ordinal);
        Assert.Contains("if (!canApply() || _state.value.isStreaming) return@afterPendingWrites\n                    client.api.deleteConversation", delete, StringComparison.Ordinal);
        Assert.Contains("if (canApply()) client.api.getConversation", open, StringComparison.Ordinal);
        Assert.Contains("scope.onCurrentRoute { it.api.listConversations() }", list, StringComparison.Ordinal);
        Assert.Contains("scope.isCurrent() && currentCoroutineContext().isActive", list, StringComparison.Ordinal);
        Assert.Contains("container.client.value?.takeIf(container::ownsCurrentClient)", vm, StringComparison.Ordinal);
    }

    private static string Between(string text, string start, string end)
    {
        int begin = text.IndexOf(start, StringComparison.Ordinal);
        int finish = text.IndexOf(end, Math.Max(0, begin), StringComparison.Ordinal);
        Assert.True(begin >= 0 && finish > begin);
        return text[begin..finish];
    }

    private static string Read(string name)
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            string path = Path.Combine(current.FullName, "src", "PaRuX.Android", "app", "src", "main",
                "java", "com", "parux", "android", "ui", "chat", name);
            if (File.Exists(Path.Combine(current.FullName, "PaRuX.sln")) && File.Exists(path))
                return File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
