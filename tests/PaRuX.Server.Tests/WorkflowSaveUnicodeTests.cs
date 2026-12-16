using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSaveUnicodeTests
{
    [Theory]
    [InlineData("name", "The workflow name", "Il nome del workflow")]
    [InlineData("description", "The description", "La descrizione")]
    [InlineData("step-name", "Step 2 name", "Il nome del passaggio 2")]
    [InlineData("step-goal", "Step 2 goal", "L’obiettivo del passaggio 2")]
    [InlineData("role", "Step 2 role", "Il ruolo del passaggio 2")]
    public void Refuses_each_lossy_field_without_echoing_private_text(string field, string en, string it)
    {
        foreach (char invalid in new[] { (char)0xd800, (char)0xdc00 })
        {
            var steps = Steps();
            string name = "Fixture", description = "Private draft";
            string malformed = "private-canary" + invalid;
            switch (field)
            {
                case "name": name = malformed; break;
                case "description": description = malformed; break;
                case "step-name": steps[1].Name = malformed; break;
                case "step-goal": steps[1].Goal = malformed; break;
                case "role": steps[1].Role = malformed; break;
            }
            string english = Assert.IsType<string>(WorkflowStepEditor.ValidateForSave(name, description, steps, false));
            string italian = Assert.IsType<string>(WorkflowStepEditor.ValidateForSave(name, description, steps, true));
            Assert.StartsWith(en, english);
            Assert.StartsWith(it, italian);
            Assert.DoesNotContain("private-canary", english);
            Assert.DoesNotContain("private-canary", italian);
        }
    }

    [Fact]
    public void Preserves_exact_valid_unicode_and_existing_roles_and_inputs_through_wire_roundtrip()
    {
        var request = new CreateWorkflowRequest
        {
            Name = "Plan 😀 �",
            Description = "Résumé 東京",
            Steps = Steps(),
        };
        request.Steps[1].Name = "Résumé 😀";
        request.Steps[1].Goal = "Keep exact \n and \t � and 🐈";
        request.Steps[1].Role = "ui-verification"; // Existing role; authoring policy must not reinterpret it.
        Assert.Null(WorkflowStepEditor.ValidateForSave(request.Name, request.Description, request.Steps, false));

        byte[] wire = JsonSerializer.SerializeToUtf8Bytes(request);
        var decoded = Assert.IsType<CreateWorkflowRequest>(JsonSerializer.Deserialize<CreateWorkflowRequest>(wire));
        var receipt = new WorkflowDto
        {
            Id = Guid.NewGuid().ToString("N"), VersionNumber = 1, Name = decoded.Name,
            Description = decoded.Description, Steps = decoded.Steps
        };
        Assert.True(WorkflowStepEditor.ConfirmsSavedVersion(request, previous: null, receipt));
        Assert.Equal(new[] { 0 }, decoded.Steps[1].DependsOnStepIndexes);
    }

    [Fact]
    public void Existing_blank_or_bad_graph_still_refuses_first()
    {
        var steps = Steps();
        steps[1].DependsOnStepIndexes = [1];
        Assert.Equal("Enter a workflow name.", WorkflowStepEditor.ValidateForSave("", null, steps, false));
        Assert.Equal("Step 2: dependency 2 must point to an earlier step.",
            WorkflowStepEditor.ValidateForSave("Fixture", null, steps, false));
    }

    [Fact]
    public void Shared_create_copy_revise_restore_save_path_refuses_before_sending_or_freezing()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int check = view.IndexOf("WorkflowStepEditor.ValidateForSave(draftName, draftDescription, steps", StringComparison.Ordinal);
        Assert.True(check >= 0);
        int request = view.IndexOf("var request = new CreateWorkflowRequest", check, StringComparison.Ordinal);
        int dispatch = view.IndexOf("WorkflowClient.Current.SaveAuthoringDraftAsync(editorPeer!, request", request, StringComparison.Ordinal);
        Assert.True(request > check && dispatch > request);
        Assert.Contains("args.Cancel = true;", view[check..request]);
        Assert.Contains("return;", view[check..request]);
        Assert.Contains("Name = draftName,", view[request..dispatch]);
        Assert.Contains("Description = draftDescription,", view[request..dispatch]);
        Assert.Contains("Steps = WorkflowStepEditor.Copy(steps)", view[request..dispatch]);
    }

    private static List<WorkflowStepTemplate> Steps() =>
        [new() { Name = "Source", Goal = "Neutral input" },
         new() { Name = "Compare", Goal = "Compare this input", Role = "review", DependsOnStepIndexes = [0] }];
}
