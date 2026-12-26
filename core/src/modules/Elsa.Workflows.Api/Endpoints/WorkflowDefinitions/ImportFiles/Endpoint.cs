using Elsa.Authorization;
using Elsa.Abstractions;
using Elsa.Workflows.Api.Models;
using Elsa.Workflows.Api.Security;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Models;
using FastEndpoints;
using JetBrains.Annotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace Elsa.Workflows.Api.Endpoints.WorkflowDefinitions.ImportFiles;

/// <summary>
/// Imports JSON and/or ZIP files containing a workflow definitions.
/// </summary>
[PublicAPI]
internal class ImportFiles : ElsaEndpoint<WorkflowDefinitionModel>
{
    private readonly IWorkflowDefinitionStore _workflowDefinitionStore;
    private readonly IWorkflowDefinitionImporter _workflowDefinitionImporter;
    private readonly IApiSerializer _apiSerializer;
    private readonly IAuthorizationService _authorizationService;
    private readonly WorkflowDefinitionScriptAuthorizationService _scriptAuthorizationService;

    /// <inheritdoc />
    public ImportFiles(
        IWorkflowDefinitionStore workflowDefinitionStore,
        IWorkflowDefinitionImporter workflowDefinitionImporter,
        IApiSerializer apiSerializer,
        IAuthorizationService authorizationService,
        WorkflowDefinitionScriptAuthorizationService scriptAuthorizationService)
    {
        _workflowDefinitionStore = workflowDefinitionStore;
        _workflowDefinitionImporter = workflowDefinitionImporter;
        _apiSerializer = apiSerializer;
        _authorizationService = authorizationService;
        _scriptAuthorizationService = scriptAuthorizationService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Post("workflow-definitions/import-files");
        RequirePermission(Elsa.Workflows.Api.Permissions.WorkflowPermissions.Definitions, CoreVerbs.Write);
        AllowFileUploads();
    }

    /// <inheritdoc />
    public override async Task HandleAsync(WorkflowDefinitionModel model, CancellationToken cancellationToken)
    {
        await using var mutationLock = await WorkflowDefinitionMutationLock.AcquireAsync(HttpContext.RequestServices, cancellationToken);

        if (Files.Any())
        {
            var readResult = await WorkflowDefinitionImportFileReader.ReadAsync(Files, _apiSerializer, () => HttpContext.Response.HasStarted, cancellationToken);
            if (readResult.ErrorMessage != null)
            {
                AddError(readResult.ErrorMessage);
                if (!HttpContext.Response.HasStarted)
                    await Send.ErrorsAsync(400, cancellationToken);

                return;
            }

            var models = readResult.Models;
            if (!await AuthorizePythonUsageAsync(models, cancellationToken))
                return;

            var authorizationResult = await _authorizationService.AuthorizeWorkflowDefinitionImportsAsync(User, _workflowDefinitionStore, models, cancellationToken);

            if (!authorizationResult.Succeeded)
            {
                await Send.ForbiddenAsync(cancellationToken);
                return;
            }

            var results = await ImportWorkflowDefinitionsAsync(models, cancellationToken);

            if (HttpContext.Response.HasStarted)
                return;

            if (ValidationFailed)
            {
                // What was imported before or after the one that failed stays imported, so the answer says which.
                var errors = new CodedErrorResponse(StatusCodes.Status400BadRequest, "import_incomplete", "One or more errors occurred!", new Dictionary<string, string[]>
                {
                    ["generalErrors"] = ValidationFailures.Select(failure => failure.ErrorMessage).ToArray()
                });
                HttpContext.MarkResponseStart();
                HttpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                await HttpContext.Response.WriteAsJsonAsync(new
                {
                    errors.StatusCode, errors.Code, errors.Message, errors.Errors,
                    Count = results.Count(result => result.Succeeded),
                    Results = results
                }, cancellationToken);
                return;
            }

            await Send.OkAsync(new { Count = results.Count, Results = results }, cancellationToken);
        }

        if (ValidationFailed && !HttpContext.Response.HasStarted)
            await Send.ErrorsAsync(400, cancellationToken);
    }

    private async Task<bool> AuthorizePythonUsageAsync(IEnumerable<WorkflowDefinitionModel> models, CancellationToken cancellationToken)
    {
        foreach (var model in models)
        {
            var scriptAuthorizationResult = await _scriptAuthorizationService.AuthorizeAsync(model, cancellationToken);
            if (!scriptAuthorizationResult.Succeeded)
            {
                await WorkflowDefinitionScriptAuthorizationFailure.SendAsync(scriptAuthorizationResult, message => AddError(message), Send.ErrorsAsync, cancellationToken);
                return false;
            }
        }

        return true;
    }

    private async Task<List<ImportedWorkflowDefinition>> ImportWorkflowDefinitionsAsync(IEnumerable<WorkflowDefinitionModel> models, CancellationToken cancellationToken)
    {
        var results = new List<ImportedWorkflowDefinition>();
        foreach (var model in models)
        {
            if (HttpContext.Response.HasStarted)
                return results;

            var result = await ImportSingleWorkflowDefinitionAsync(model, cancellationToken);
            var imported = result.WorkflowDefinition;
            results.Add(new(
                result.Succeeded ? imported.DefinitionId : model.DefinitionId,
                model.Name?.Trim(),
                result.Succeeded,
                result.Succeeded ? [] : result.ValidationErrors.Select(error => error.Message).ToArray()));
        }

        return results;
    }

    private async Task<ImportWorkflowResult> ImportSingleWorkflowDefinitionAsync(WorkflowDefinitionModel model, CancellationToken cancellationToken)
    {
        // Import workflow
        var saveWorkflowRequest = new SaveWorkflowDefinitionRequest
        {
            Model = model,
            Publish = false,
        };

        var result = await _workflowDefinitionImporter.ImportAsync(saveWorkflowRequest, cancellationToken);

        if (result.Succeeded)
            return result;

        foreach (var validationError in result.ValidationErrors)
            AddError(validationError.Message);

        return result;
    }
}
