using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Testing.Shared.Authorization;
using Elsa.UnitTests.Shared;
using Elsa.Workflows.Api.Features;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Models;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Elsa.Workflows.Api.UnitTests.Endpoints.WorkflowDefinitions;

[Collection(nameof(FastEndpointsCollection))]
public class ImportFilesEndpointTests : IAsyncLifetime
{
    private readonly IWorkflowDefinitionImporter _importer = Substitute.For<IWorkflowDefinitionImporter>();
    private AuthorizationTestHost _host = null!;

    public async Task InitializeAsync()
    {
        _importer.ImportAsync(default!).ReturnsForAnyArgs(call =>
        {
            var model = call.Arg<SaveWorkflowDefinitionRequest>().Model;
            var definition = new WorkflowDefinition { Id = "version", DefinitionId = $"stored-{model.Name}" };
            return model.Name == "bad"
                ? new ImportWorkflowResult(false, definition, [new("Two activities have the same ID.")])
                : new ImportWorkflowResult(true, definition, []);
        });
        _host = await AuthorizationTestHost.StartAsync<WorkflowsApiFeature>(
            type => type.Namespace == "Elsa.Workflows.Api.Endpoints.WorkflowDefinitions.ImportFiles",
            services =>
            {
                services.AddElsa(elsa => elsa.UseWorkflowsApi());
                services.AddSingleton(_importer);
            });
    }

    public async Task DisposeAsync()
    {
        FastEndpointsResolver.Reset();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task AllImported_ReturnsCountAndStoredIds()
    {
        using var response = await ImportAsync("one", "two");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, body.GetProperty("count").GetInt32());
        Assert.Equal(["stored-one", "stored-two"], body.GetProperty("results").EnumerateArray().Select(x => x.GetProperty("definitionId").GetString()));
    }

    [Fact]
    public async Task OneFails_StaysBadRequestAndSaysWhichWereImported()
    {
        using var response = await ImportAsync("one", "bad", "two");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("import_incomplete", body.GetProperty("code").GetString());
        Assert.Equal("Two activities have the same ID.", body.GetProperty("errors").GetProperty("generalErrors")[0].GetString());
        Assert.Equal([true, false, true], body.GetProperty("results").EnumerateArray().Select(x => x.GetProperty("succeeded").GetBoolean()));
    }

    private async Task<HttpResponseMessage> ImportAsync(params string[] names)
    {
        var form = new MultipartFormDataContent();
        foreach (var name in names)
            form.Add(new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json"), "files", $"{name}.json");
        foreach (var part in form)
            part.Headers.ContentType = new("application/json");
        return await _host.SendAsync(HttpMethod.Post, "/workflow-definitions/import-files", "workflows/definitions:write", content: form);
    }
}
