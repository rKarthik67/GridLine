using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Preconic.Controllers;

/// <summary>
/// Base class for every API controller: all routes start with /api, and [ApiController] gives
/// attribute routing and automatic 400 answers when a request body can't be read.
/// Errors thrown inside an action (ApiException, database errors) are turned into problem JSON
/// by the error middleware in Infrastructure/Errors.cs, exactly as in the first API.
/// </summary>
[ApiController]
[Route("api")]
public abstract class ApiControllerBase : ControllerBase
{
    /// <summary>
    /// Answers with a value whose type is only known at run time: an IResult (Results.Ok, Results.File, ...)
    /// is executed as-is, anything else is sent as JSON with 200 OK.
    /// </summary>
    protected IActionResult Reply(object? value) => value is IResult result ? new ResultAction(result) : Ok(value);

    sealed class ResultAction(IResult result) : IActionResult
    {
        public Task ExecuteResultAsync(ActionContext context) => result.ExecuteAsync(context.HttpContext);
    }

    /// <summary>
    /// Same answer shape as Infrastructure/Errors.cs when the request can't be read
    /// (bad JSON, missing body, missing or wrong query value): { title, detail, status, code, errors, traceId }.
    /// The messages are worded like the first API's, so the web app shows the same text.
    /// </summary>
    public static IActionResult InvalidModelState(ActionContext context)
    {
        var message = FirstProblem(context);
        var traceId = context.HttpContext.TraceIdentifier;
        var body = JsonSerializer.Serialize(
            new { title = message, detail = message, status = 400, code = "invalid", errors = (object?)null, traceId },
            JsonSerializerOptions.Web);
        return new ContentResult
        {
            StatusCode = 400,
            ContentType = "application/problem+json",
            Content = body,
        };
    }

    static string FirstProblem(ActionContext context)
    {
        var parameters = context.ActionDescriptor.Parameters;
        foreach (var (key, entry) in context.ModelState)
        {
            if (entry.Errors.Count == 0)
            {
                continue;
            }
            var parameter = parameters.FirstOrDefault(p => string.Equals(
                p.Name, key, StringComparison.OrdinalIgnoreCase));
            var fromBody = parameter?.BindingInfo?.BindingSource == BindingSource.Body
                || key.StartsWith('$')
                || parameters.Any(p => p.BindingInfo?.BindingSource == BindingSource.Body
                    && key.StartsWith(p.Name + "."));
            if (fromBody || parameter == null)
            {
                return "Some of the data sent was not in the right format.";
            }
            var typeName = TypeName(parameter.ParameterType);
            var source = parameter.BindingInfo?.BindingSource == BindingSource.Path ? "route" : "query string";
            if (entry.AttemptedValue is { Length: > 0 } attempted)
            {
                return $"Failed to bind parameter \"{typeName} {parameter.Name}\" from \"{attempted}\".";
            }
            return $"Required parameter \"{typeName} {parameter.Name}\" was not provided from {source}.";
        }
        return "Some of the data sent was not in the right format.";
    }

    static string TypeName(Type t)
    {
        var inner = Nullable.GetUnderlyingType(t);
        if (inner != null)
        {
            return TypeName(inner) + "?";
        }
        return t == typeof(string) ? "string"
            : t == typeof(long) ? "long"
            : t == typeof(int) ? "int"
            : t == typeof(short) ? "short"
            : t == typeof(bool) ? "bool"
            : t == typeof(decimal) ? "decimal"
            : t == typeof(double) ? "double"
            : t.Name;
    }
}
