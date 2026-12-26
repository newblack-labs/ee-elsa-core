namespace Elsa.Workflows.Api.Endpoints.WorkflowDefinitions.ImportFiles;

/// <summary>What became of one workflow definition of an import.</summary>
/// <param name="DefinitionId">The definition it was stored as. For one that failed, the ID its file gave, if any.</param>
internal record ImportedWorkflowDefinition(string? DefinitionId, string? Name, bool Succeeded, IReadOnlyCollection<string> Errors);
