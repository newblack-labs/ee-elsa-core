using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Elsa.Common.Services;
using Elsa.Extensions;
using Elsa.Testing.Shared.Authorization;
using Elsa.UnitTests.Shared;
using Elsa.Workflows.Api.Features;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Stores;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Stores;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Elsa.Workflows.Api.UnitTests.Endpoints.WorkflowInstances;

[Collection(nameof(FastEndpointsCollection))]
public class WorkflowInstanceEndpointTests : IAsyncLifetime
{
    private readonly MemoryWorkflowInstanceStore _instances = new(new MemoryStore<WorkflowInstance>());
    private readonly MemoryWorkflowDefinitionStore _definitions = new(new MemoryStore<WorkflowDefinition>());
    private readonly MemoryWorkflowExecutionLogStore _journal = new(new MemoryStore<WorkflowExecutionLogRecord>());
    private readonly IWorkflowCancellationService _cancellation = Substitute.For<IWorkflowCancellationService>();
    private AuthorizationTestHost _host = null!;

    public async Task InitializeAsync()
    {
        _cancellation.CancelWorkflowAsync(default!).ReturnsForAnyArgs(true);
        _host = await AuthorizationTestHost.StartAsync<WorkflowsApiFeature>(
            type => type.Namespace is "Elsa.Workflows.Api.Endpoints.WorkflowInstances.Cancel"
                or "Elsa.Workflows.Api.Endpoints.WorkflowInstances.List"
                or "Elsa.Workflows.Api.Endpoints.WorkflowInstances.Journal.List"
                or "Elsa.Workflows.Api.Endpoints.WorkflowInstances.Journal.FilteredList",
            services =>
            {
                services.AddElsa(elsa => elsa.UseWorkflowsApi());
                services.AddSingleton<IWorkflowInstanceStore>(_instances);
                services.AddSingleton<IWorkflowDefinitionStore>(_definitions);
                services.AddSingleton<IWorkflowExecutionLogStore>(_journal);
                services.AddSingleton(_cancellation);
            });
    }

    public async Task DisposeAsync()
    {
        FastEndpointsResolver.Reset();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task Cancel_RunningInstance_ReturnsOk()
    {
        await SaveInstanceAsync("running", WorkflowStatus.Running);
        using var response = await CancelAsync("running");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Cancel_UnknownInstance_ReturnsNotFoundWithCode()
    {
        using var response = await CancelAsync("missing");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("workflow_instance_not_found", (await ReadAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Cancel_FinishedInstance_SaysSoAndStillCancelsWhatItStarted()
    {
        await SaveInstanceAsync("finished", WorkflowStatus.Finished);
        using var response = await CancelAsync("finished");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("workflow_instance_finished", (await ReadAsync(response)).GetProperty("code").GetString());
        await _cancellation.Received(1).CancelWorkflowAsync("finished", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_NamesTheDefinitionThatRan()
    {
        await _definitions.SaveAsync(new WorkflowDefinition { Id = "v1", DefinitionId = "definition", Version = 1, Name = "Orders" });
        await SaveInstanceAsync("known", WorkflowStatus.Running, "v1");
        await SaveInstanceAsync("gone", WorkflowStatus.Running, "v0");

        using var response = await _host.SendAsync(HttpMethod.Get, "/workflow-instances", "workflows/instances:view");
        var items = (await ReadAsync(response)).GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!);

        Assert.Equal("Orders", items["known"].GetProperty("definitionName").GetString());
        Assert.True(!items["gone"].TryGetProperty("definitionName", out var name) || name.ValueKind == JsonValueKind.Null);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("?includeState=true", true)]
    [InlineData("?includeState=false", false)]
    public async Task Journal_LeavesStateOutOnlyWhenAsked(string query, bool hasState)
    {
        await SaveEntryAsync("1", "Write", "Started", "hello");
        using var response = await _host.SendAsync(HttpMethod.Get, "/workflow-instances/run/journal" + query, "workflows/instances:view");
        var item = Assert.Single((await ReadAsync(response)).GetProperty("items").EnumerateArray());

        Assert.Equal(hasState, item.TryGetProperty("activityState", out var state) && state.ValueKind == JsonValueKind.Object);
        Assert.Equal("hello", item.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("FETCH", "2")]
    [InlineData("started", "1")]
    [InlineData("refused", null)] // in a message only, which a host may mask
    public async Task Journal_SearchesNamesAndEventsButNotMessages(string term, string? expectedId)
    {
        await SaveEntryAsync("1", "Write", "Started", null);
        await SaveEntryAsync("2", "Fetch order", "Faulted", "The server refused it");

        using var response = await _host.SendAsync(HttpMethod.Post, "/workflow-instances/run/journal", "workflows/instances:view",
            content: JsonContent.Create(new { filter = new { searchTerm = term } }));

        Assert.Equal(expectedId, (await ReadAsync(response)).GetProperty("items").EnumerateArray().SingleOrDefault() is { ValueKind: JsonValueKind.Object } item ? item.GetProperty("id").GetString() : null);
    }

    private Task<HttpResponseMessage> CancelAsync(string id) => _host.SendAsync(HttpMethod.Post, $"/cancel/workflow-instances/{id}", "workflows/instances:cancel");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task SaveInstanceAsync(string id, WorkflowStatus status, string versionId = "v1") =>
        await _instances.SaveAsync(new WorkflowInstance { Id = id, DefinitionId = "definition", DefinitionVersionId = versionId, Version = 1, Status = status });

    private Task SaveEntryAsync(string id, string name, string eventName, string? message) => _journal.AddAsync(new WorkflowExecutionLogRecord
    {
        Id = id, WorkflowInstanceId = "run", WorkflowDefinitionId = "definition", WorkflowDefinitionVersionId = "v1", ActivityInstanceId = id, ActivityId = id, ActivityNodeId = id,
        ActivityType = "Elsa.Test", ActivityTypeVersion = 1, ActivityName = name, EventName = eventName, Message = message, Sequence = int.Parse(id),
        ActivityState = new Dictionary<string, object> { ["Text"] = "value" }
    });
}
