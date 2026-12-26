namespace Elsa.Workflows.Api.Models;

/// <summary>An error in the shape of the other endpoints' errors, with a code that stays the same when the message changes.</summary>
internal record CodedErrorResponse(int StatusCode, string Code, string Message, IDictionary<string, string[]> Errors)
{
    public static CodedErrorResponse Create(int statusCode, string code, string message) =>
        new(statusCode, code, message, new Dictionary<string, string[]> { ["generalErrors"] = [message] });
}
