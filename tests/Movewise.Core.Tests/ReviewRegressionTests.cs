using System.Net;
using System.Text.Json.Nodes;
using Movewise.Core.Deploy;
using Movewise.Core.Export;
using Movewise.Core.Mapping;
using Movewise.Core.Preflight;
using Movewise.Core.Registry;
using Movewise.Core.Tenants;
namespace Movewise.Core.Tests;

/// <summary>Bugs found in the 0.3.0 review, each kept from coming back.</summary>
public class ReviewRegressionTests
{
    static readonly TenantInfo Src = new("src", "Contoso", "contoso.onmicrosoft.com", "contoso.com", "a@contoso.com", "A", false, [], [], []);
    static readonly TenantInfo Dst = new("dst", "Fabrikam", "fabrikam.onmicrosoft.com", "fabrikam.com", "a@fabrikam.com", "A", false,
        [Access.DirectoryRoles.GlobalAdministrator], [], []) { ServicePlans = new HashSet<string>(["AAD_PREMIUM", "INTUNE_A"], StringComparer.OrdinalIgnoreCase) };
    static DeployRun Run(DeployStep step, RunKind kind = RunKind.Policies) => new()
    {
        RunId = "r", Started = DateTimeOffset.Now, SourceTenantId = "src", SourceName = "s", DestinationTenantId = "dst", DestinationName = "d", Steps = [step], Kind = kind,
    };

    [Fact]
    public async Task An_update_that_clears_assignments_sends_the_empty_list_and_rollback_puts_them_back()
    {
        var type = ResourceRegistry.Get(ResourceRegistry.DeviceConfiguration);
        const string existing = """{ "id": "d1", "displayName": "Wifi", "@odata.type": "#microsoft.graph.windows10GeneralConfiguration" }""";
        var path = type.CreatePath;
        var destination = new FakeGraph().Collection(type.ListPath, existing).Object($"{path}/d1", existing)
            .Collection($"{path}/d1/assignments", """{ "id": "x", "target": { "@odata.type": "#microsoft.graph.allDevicesAssignmentTarget" } }""");
        var settings = JsonNode.Parse("""{ "displayName": "Wifi", "@odata.type": "#microsoft.graph.windows10GeneralConfiguration", "assignments": [] }""")!.AsObject();
        var item = new ExportedResource(type, "s1", "Wifi", settings, []);
        var report = await PreflightCheck.RunAsync(new TenantClients(destination), Dst, [item], new MappingPlan([]), new PreflightChoices { NameConflicts = ConflictChoice.Update });
        Assert.Equal(["assignments"], Assert.Single(report.Policies).ChangedSettings);
        var run = DeployPlanner.Plan(report, new MappingPlan([]), Src, Dst);
        await Deployer.RunAsync(destination, run, () => Task.CompletedTask);
        Assert.Equal(StepStatus.Done, run.Steps[0].Status);
        var sent = Assert.Single(destination.Posts);
        Assert.Equal($"{path}/d1/assign", sent.Path);
        Assert.Empty(sent.Body["assignments"]!.AsArray());

        await Deployer.RollbackAsync(destination, run, () => Task.CompletedTask);

        Assert.Equal(StepStatus.RolledBack, run.Steps[0].Status);
        Assert.Single(destination.Posts[^1].Body["assignments"]!.AsArray());
    }

    [Fact]
    public async Task An_update_from_a_source_without_an_assignment_list_leaves_the_assignments_alone()
    {
        var type = ResourceRegistry.Get(ResourceRegistry.DeviceConfiguration);
        const string existing = """{ "id": "d1", "displayName": "Wifi", "description": "old" }""";
        var destination = new FakeGraph().Collection(type.ListPath, existing).Object($"{type.CreatePath}/d1", existing)
            .Collection($"{type.CreatePath}/d1/assignments", """{ "id": "x", "target": { "@odata.type": "#microsoft.graph.allDevicesAssignmentTarget" } }""");
        var item = new ExportedResource(type, "s1", "Wifi", JsonNode.Parse("""{ "displayName": "Wifi", "description": "new" }""")!.AsObject(), []);

        var report = await PreflightCheck.RunAsync(new TenantClients(destination), Dst, [item], new MappingPlan([]), new PreflightChoices { NameConflicts = ConflictChoice.Update });
        var run = DeployPlanner.Plan(report, new MappingPlan([]), Src, Dst);
        await Deployer.RunAsync(destination, run, () => Task.CompletedTask);

        Assert.Equal(["description"], Assert.Single(report.Policies).ChangedSettings);
        Assert.Equal((StepStatus.Done, "Updated: description."), (run.Steps[0].Status, run.Steps[0].Message));
        Assert.Empty(destination.Posts);
    }

    [Theory]
    [InlineData("""[ { "id": "new", "mobileAppIdentifier": { "bundleId": "new" } } ]""", """[{"mobileAppIdentifier":{"bundleId":"new"}}]""")]
    [InlineData("[]", "[]")]
    public async Task An_update_that_changes_apps_says_so_and_rollback_puts_them_back(string apps, string sent)
    {
        var (graph, run) = await UpdateAppsAsync($$"""{ "displayName": "MAM", "assignments": [], "apps": {{apps}} }""");
        var step = run.Steps[0];

        Assert.Equal((StepStatus.Done, "Updated: apps."), (step.Status, step.Message));
        Assert.Equal(sent, Assert.Single(graph.Posts).Body["apps"]!.ToJsonString());

        await Deployer.RollbackAsync(graph, run, () => Task.CompletedTask);

        Assert.Equal((StepStatus.RolledBack, "Put back as it was."), (step.Status, step.Message));
        Assert.Equal(2, graph.Posts.Count);
        Assert.EndsWith("/d1/targetApps", graph.Posts[1].Path);
        Assert.Equal("""[{"mobileAppIdentifier":{"bundleId":"old"}}]""", graph.Posts[1].Body["apps"]!.ToJsonString());
        // Apps can't be part of a PATCH.
        Assert.DoesNotContain(graph.Patches, p => p.Body.AsObject().ContainsKey("apps"));
    }

    [Fact]
    public async Task Rollback_says_when_an_earlier_version_kept_no_copy_of_the_apps()
    {
        var (graph, run) = await UpdateAppsAsync("""{ "displayName": "MAM", "assignments": [], "apps": [ { "mobileAppIdentifier": { "bundleId": "new" } } ] }""");
        run.Steps[0].Previous!.Remove("apps");

        await Deployer.RollbackAsync(graph, run, () => Task.CompletedTask);

        Assert.Contains("except the apps", run.Steps[0].Message);
        Assert.Single(graph.Posts);
    }

    [Fact]
    public async Task An_update_from_a_source_without_an_app_list_leaves_the_apps_alone()
    {
        var (graph, run) = await UpdateAppsAsync("""{ "displayName": "MAM", "description": "new", "assignments": [] }""");

        Assert.Equal("Updated: description.", run.Steps[0].Message);
        Assert.Empty(graph.Posts);
    }

    /// <summary>Updates an app protection policy that covers the app "old" to the given settings.</summary>
    static async Task<(FakeGraph Graph, DeployRun Run)> UpdateAppsAsync(string desired)
    {
        var type = ResourceRegistry.Get(ResourceRegistry.IosAppProtectionPolicy);
        const string existing = """{ "id": "d1", "displayName": "MAM", "apps": [ { "id": "old", "mobileAppIdentifier": { "bundleId": "old" } } ] }""";
        var graph = new FakeGraph().Collection(type.ListPath, existing).Object(type.ItemPath!.Replace("{id}", "d1"), existing);
        var item = new ExportedResource(type, "s1", "MAM", JsonNode.Parse(desired)!.AsObject(), []);
        var report = await PreflightCheck.RunAsync(new TenantClients(graph), Dst, [item], new MappingPlan([]), new PreflightChoices { NameConflicts = ConflictChoice.Update });
        var run = DeployPlanner.Plan(report, new MappingPlan([]), Src, Dst);
        await Deployer.RunAsync(graph, run, () => Task.CompletedTask);
        return (graph, run);
    }

    [Fact]
    public async Task A_new_policy_without_assignments_sends_none()
    {
        var type = ResourceRegistry.Get(ResourceRegistry.DeviceConfiguration);
        var graph = new FakeGraph();
        var step = new DeployStep { Key = "k", TargetType = type.Id, SourceId = "s", DisplayName = "Wifi", Body = new JsonObject { ["displayName"] = "Wifi" }, Assignments = [] };

        await Deployer.RunAsync(graph, Run(step), () => Task.CompletedTask);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(type.CreatePath, Assert.Single(graph.Posts).Path);
    }

    [Fact]
    public async Task A_retry_does_not_claim_a_rule_that_was_there_before()
    {
        var shell = new FakePowerShell().Failing("New-AntiPhishRule", new PowerShellException("The rule 'Execs' already exists."));
        var step = new DeployStep { Key = "k", TargetType = ResourceRegistry.AntiPhishPolicy, SourceId = "s", DisplayName = "Execs",
            Body = JsonNode.Parse("""{ "Name": "Execs" }""")!.AsObject(), Rules = JsonNode.Parse("""[ { "Name": "Execs", "SentTo": ["a@b.c"] } ]""")!.AsArray() };
        var run = Run(step);
        var tenant = new TenantClients(new FakeGraph(), Exchange: shell);
        await Deployer.RunAsync(tenant, run, () => Task.CompletedTask);
        Assert.Equal(StepStatus.Failed, step.Status);
        await Deployer.RunAsync(tenant, run, () => Task.CompletedTask);
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("already exists", step.Message);
        Assert.Empty(step.CreatedRules);
        await Deployer.RollbackAsync(tenant, run, () => Task.CompletedTask);
        Assert.Equal(StepStatus.RolledBack, step.Status);
        Assert.Empty(shell.CallsTo("Remove-AntiPhishRule"));
    }

    [Fact]
    public async Task A_retry_claims_the_rule_an_unanswered_attempt_created()
    {
        var shell = new FakePowerShell().Failing("New-AntiPhishRule", new PowerShellException("The operation has timed out."), times: 1);
        var step = new DeployStep { Key = "k", TargetType = ResourceRegistry.AntiPhishPolicy, SourceId = "s", DisplayName = "Execs",
            Body = JsonNode.Parse("""{ "Name": "Execs" }""")!.AsObject(), Rules = JsonNode.Parse("""[ { "Name": "Execs", "SentTo": ["a@b.c"] } ]""")!.AsArray() };
        var run = Run(step);
        var tenant = new TenantClients(new FakeGraph(), Exchange: shell);
        await Deployer.RunAsync(tenant, run, () => Task.CompletedTask);
        Assert.Equal("Execs", step.PendingRule);

        shell.Failing("New-AntiPhishRule", new PowerShellException("The rule 'Execs' already exists."));
        await Deployer.RunAsync(tenant, run, () => Task.CompletedTask);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Null(step.PendingRule);
        Assert.Equal(["Execs"], step.CreatedRules);
    }

    [Fact]
    public async Task An_app_update_recovers_after_its_registration_lookup_failed_once()
    {
        var fail = true;
        var graph = new FakeGraph().Answer(p =>
        {
            if (p.StartsWith("v1.0/applications?")) { if (fail) { fail = false; throw new HttpRequestException("dropped"); } return JsonNode.Parse("""{ "value": [ { "id": "reg" } ] }""")!.AsObject(); }
            return JsonNode.Parse("""{ "id": "sp", "notes": "old" }""")!.AsObject();
        });
        var step = new DeployStep { Key = "k", TargetType = ResourceRegistry.AppRegistration, SourceId = "s", DisplayName = "HR", AppId = "app", UpdateOf = "sp",
            Body = JsonNode.Parse("""{ "notes": "new" }""")!.AsObject(), Owners = new JsonArray("u1") };
        var run = Run(step, RunKind.Applications);
        await AppDeployer.RunAsync(graph, run, () => Task.CompletedTask);
        Assert.Equal(StepStatus.Failed, step.Status);
        await AppDeployer.RunAsync(graph, run, () => Task.CompletedTask);
        Assert.True(step.Status == StepStatus.Done, $"{step.Status}: {step.Message}");
        Assert.Equal("reg", step.DestinationId);
        Assert.Equal("v1.0/applications/reg/owners/$ref", Assert.Single(graph.Posts).Path);
        Assert.Equal("old", step.Previous!["notes"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_app_update_an_earlier_version_left_stuck_can_be_finished()
    {
        var graph = new FakeGraph().Answer(p => p.StartsWith("v1.0/applications?")
            ? JsonNode.Parse("""{ "value": [ { "id": "reg" } ] }""")!.AsObject()
            : JsonNode.Parse("""{ "id": "sp" }""")!.AsObject());
        var step = new DeployStep { Key = "k", TargetType = ResourceRegistry.AppRegistration, SourceId = "s", DisplayName = "HR", AppId = "app", UpdateOf = "sp",
            Body = JsonNode.Parse("""{ "notes": "new" }""")!.AsObject(), Owners = new JsonArray("u1"), CreatedRules = ["app"],
            Previous = JsonNode.Parse("""{ "notes": "old" }""")!.AsObject(), ServicePrincipalId = "sp", Status = StepStatus.Failed };

        await AppDeployer.RunAsync(graph, Run(step, RunKind.Applications), () => Task.CompletedTask);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(["app"], step.CreatedRules);
    }

    [Fact]
    public async Task An_unedited_mapping_csv_keeps_automatic_matches()
    {
        var m = new Mapping.Mapping { TargetType = ResourceRegistry.Domain, Source = new ObjectRef("partner.org", "partner.org"), UsedBy = [] };
        m.Resolve(MatchKind.External, new ObjectRef("partner.org", "partner.org"));
        var plan = new MappingPlan([m]);
        var csv = MappingCsv.Write(plan);
        // Also after the admin decided otherwise, then loaded the file to go back.
        m.RemoveFromPolicies();
        MappingCsv.Read(plan, csv);
        Assert.Equal(MatchKind.External, m.Kind);
        var report = await PreflightCheck.RunAsync(new TenantClients(new FakeGraph().Collection("v1.0/domains?$select=id,isVerified,isInitial,isDefault")), Dst, [], plan, new PreflightChoices());
        Assert.False(report.HasBlockers);

        // A different destination is still the admin's decision, which pre-flight checks.
        MappingCsv.Read(plan, csv.Replace("map,partner.org,partner.org", "map,other.org,other.org"));
        Assert.Equal((MatchKind.Manual, "other.org"), (m.Kind, m.Destination!.Id));
    }

    [Fact]
    public void Csv_files_neutralize_formulas_and_the_mapping_reads_them_back()
    {
        var step = new DeployStep { Key = "k", TargetType = ResourceRegistry.Group, SourceId = "s", DisplayName = "=HYPERLINK(\"http://x\")", Body = [] };
        Assert.Contains("\"'=HYPERLINK", DeployReportCsv.Write(Run(step)));

        var type = ResourceRegistry.Get(ResourceRegistry.DeviceConfiguration);
        var policy = Transformer.Transform(new ExportedResource(type, "s", "=1+1", [], []), new MappingPlan([]), new TransformOptions());
        Assert.Contains("'=1+1", ReportCsv.Write(new PreflightReport([new PolicyResult(policy, Outcome.Create, [])], []), "@a", "b"));

        var m = new Mapping.Mapping { TargetType = ResourceRegistry.Group, Source = new ObjectRef("g", "=1+1"), UsedBy = [] };
        m.MapTo(new ObjectRef("d", "=2+2"));
        var plan = new MappingPlan([m]);
        var csv = MappingCsv.Write(plan);
        Assert.Contains("'=1+1", csv);
        m.Clear();
        MappingCsv.Read(plan, csv);
        Assert.Equal("=2+2", m.Destination!.DisplayName);
    }

    [Theory]
    [InlineData("""{ "error": "boom" }""", "boom")]
    [InlineData("""{ "error": { "code": 7, "message": "boom" } }""", "boom")]
    [InlineData("""[ "boom" ]""", "boom")]
    [InlineData("<html>boom</html>", "boom")]
    public async Task An_unusual_error_body_still_keeps_the_status(string body, string message)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(body) };

        var error = await GraphException.FromResponseAsync(response, default);

        Assert.Equal(HttpStatusCode.InternalServerError, error.Status);
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData("remove", "", "", MatchKind.RemoveFromPolicies)]
    [InlineData("map", "loc-dst", "HQ", MatchKind.Manual)]
    public void Importing_a_mapping_says_what_is_no_longer_created(string decision, string id, string name, MatchKind expected)
    {
        static Mapping.Mapping Location(string id)
        {
            var mapping = new Mapping.Mapping { TargetType = ResourceRegistry.NamedLocation, Source = new ObjectRef(id, id), UsedBy = [], SourceDetails = [] };
            mapping.CreateInDestination();
            return mapping;
        }
        var (changed, kept) = (Location("a"), Location("b"));
        var plan = new MappingPlan([changed, kept]);

        var result = MappingCsv.Read(plan, $"Type,SourceId,SourceName,Decision,DestinationId,DestinationName\n{ResourceRegistry.NamedLocation},a,a,{decision},{id},{name}\n{ResourceRegistry.NamedLocation},b,b,create,,\n");

        Assert.Equal(expected, changed.Kind);
        Assert.Equal(MatchKind.CreateInDestination, kept.Kind);
        Assert.Same(changed, Assert.Single(result.NoLongerCreated));
    }

    [Fact]
    public void The_set_up_by_hand_report_neutralizes_formulas()
    {
        var csv = ManualSetupCsv.Write([new ManualSetupItem("Connector", "=1+1", "a, \"b\"")], ["@warning"]);

        Assert.Equal(["Area,Name,Details", "Connector,'=1+1,\"a, \"\"b\"\"\"", "Read warning,,'@warning"], csv.TrimEnd().Split(Environment.NewLine));
    }

    static ExportedResource Item(string typeId, string json, string id)
    {
        var type = ResourceRegistry.Get(typeId);
        var settings = Normalizer.Normalize(JsonNode.Parse(json)!.AsObject(), type);
        return new ExportedResource(type, id, settings[type.IdentityProperty]!.GetValue<string>(), settings, []);
    }

    static Task<PreflightReport> UpdateExisting(string typeId, string source, string existing)
    {
        var type = ResourceRegistry.Get(typeId);
        var shell = new FakePowerShell();
        var graph = new FakeGraph();
        if (type.UsesPowerShell) shell.Returns(type.Cmdlets!.Get, existing);
        else graph.Collection(type.ListPath, existing).Object($"{type.CreatePath}/dst-1", existing);
        return PreflightCheck.RunAsync(new TenantClients(graph, Exchange: shell, Compliance: shell), Dst, [Item(typeId, source, "src-1")], new MappingPlan([]),
            new PreflightChoices { NameConflicts = ConflictChoice.Update });
    }

    const string SwitchedOn = "Existing policies that will be switched on";

    [Theory]
    [InlineData(ResourceRegistry.DlpPolicy, """{ "Name": "P", "Guid": "g", "Mode": "Enable" }""", """{ "Name": "P", "Guid": "dst-1", "Mode": "TestWithoutNotifications" }""", "Mode changes from TestWithoutNotifications to Enable")]
    [InlineData(ResourceRegistry.RetentionPolicy, """{ "Name": "P", "Guid": "g", "Enabled": true }""", """{ "Name": "P", "Guid": "dst-1", "Enabled": false }""", "Enabled changes from false to true")]
    [InlineData(ResourceRegistry.ConditionalAccessPolicy, """{ "id": "g", "displayName": "P", "state": "enabled" }""", """{ "id": "dst-1", "displayName": "P", "state": "enabledForReportingButNotEnforced" }""", "state changes from enabledForReportingButNotEnforced to enabled")]
    public async Task Updating_says_which_policies_it_switches_on(string type, string source, string existing, string expected)
    {
        var report = await UpdateExisting(type, source, existing);

        Assert.Contains(expected, Assert.Single(Assert.Single(report.Findings, f => f.Title.StartsWith(SwitchedOn)).Items));
        Assert.Equal((1, 0, 1, 1), (report.CreateCount, report.NewCount, report.ChangeCount, report.UpdateCount));
    }

    [Theory]
    // Already on: another setting changes. And the other way round: it's switched off.
    [InlineData("""{ "Name": "P", "Guid": "g", "Mode": "Enable", "Comment": "new" }""", """{ "Name": "P", "Guid": "dst-1", "Mode": "Enable", "Comment": "old" }""")]
    [InlineData("""{ "Name": "P", "Guid": "g", "Mode": "Disable" }""", """{ "Name": "P", "Guid": "dst-1", "Mode": "Enable" }""")]
    public async Task Updating_doesnt_warn_when_nothing_is_switched_on(string source, string existing)
    {
        var report = await UpdateExisting(ResourceRegistry.DlpPolicy, source, existing);

        Assert.Equal(1, report.UpdateCount);
        Assert.DoesNotContain(report.Findings, f => f.Title.StartsWith(SwitchedOn));
    }

    [Fact]
    public async Task Updating_never_switches_on_preservation_lock()
    {
        var report = await UpdateExisting(ResourceRegistry.RetentionPolicy,
            """{ "Name": "P", "Guid": "g", "Enabled": true, "Comment": "new", "RestrictiveRetention": true }""",
            """{ "Name": "P", "Guid": "dst-1", "Enabled": true, "Comment": "old", "RestrictiveRetention": false }""");

        Assert.Equal(["Comment"], Assert.Single(report.Policies).ChangedSettings);
        Assert.Contains(report.Findings, f => f.Items.Any(i => i.Contains("Preservation Lock")));
        var step = Assert.Single(DeployPlanner.Plan(report, new MappingPlan([]), Src, Dst).Steps);
        Assert.DoesNotContain("RestrictiveRetention", step.Body.ToJsonString());
    }
}
