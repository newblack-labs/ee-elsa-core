using Elsa.Authorization;
using Elsa.Abstractions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Api.Models;
using FastEndpoints;
using JetBrains.Annotations;
using Microsoft.AspNetCore.Http;

namespace Elsa.Workflows.Api.Endpoints.WorkflowInstances.Cancel;

[PublicAPI]
internal class Cancel(IWorkflowInstanceStore workflowInstanceStore, IWorkflowCancellationService workflowCancellationService)
    : ElsaEndpoint<Request>
{
    public override void Configure()
    {
        Post("/cancel/workflow-instances/{id}");
        RequirePermission(Elsa.Workflows.Api.Permissions.WorkflowPermissions.Instances, "cancel");
        //Allows for post with empty body
        Description(x => x.Accepts<Request>("*/*"), clearDefaults: true);
    }
    
    public override async Task HandleAsync(Request request, CancellationToken cancellationToken)
    {
        var instance = await workflowInstanceStore.FindAsync(new WorkflowInstanceFilter { Id = request.Id }, cancellationToken);
        var finished = instance?.Status == WorkflowStatus.Finished;

        // A finished run is still passed on: runs it started may be going, and those are cancelled with it.
        if (instance == null || !await workflowCancellationService.CancelWorkflowAsync(request.Id, cancellationToken))
        {
            await SendAsync(StatusCodes.Status404NotFound, "workflow_instance_not_found", "This run does not exist.", cancellationToken);
            return;
        }

        if (finished)
        {
            // Still a success, as it always was: a client with an older list treats an error here as a failure of its own.
            await SendAsync(StatusCodes.Status200OK, "workflow_instance_finished", "This run had already ended. Runs it started that were still going are cancelled.", cancellationToken);
            return;
        }

        await Send.OkAsync(cancellation: cancellationToken);
    }

    private Task SendAsync(int statusCode, string code, string message, CancellationToken cancellationToken)
    {
        HttpContext.MarkResponseStart();
        HttpContext.Response.StatusCode = statusCode;
        return HttpContext.Response.WriteAsJsonAsync(CodedErrorResponse.Create(statusCode, code, message), cancellationToken);
    }
}