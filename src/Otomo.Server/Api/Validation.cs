using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Otomo.Server.Api;

/// <summary>Validates request DTOs with data annotations (spec 00 §8); failures return 400 with field errors.</summary>
public sealed class ValidationFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        foreach (var argument in context.Arguments)
        {
            if (argument is null || !IsDto(argument.GetType()))
            {
                continue;
            }
            var results = new List<ValidationResult>();
            if (!Validator.TryValidateObject(argument, new ValidationContext(argument), results, validateAllProperties: true))
            {
                var errors = results
                    .SelectMany(r => (r.MemberNames.Any() ? r.MemberNames : [""]).Select(m => (Member: m, r.ErrorMessage)))
                    .GroupBy(x => JsonNamingPolicy.CamelCase.ConvertName(x.Member))
                    .ToDictionary(g => g.Key, g => g.Select(x => x.ErrorMessage ?? "Invalid value.").ToArray());
                return Problems.Result(400, "validation_failed", "Validation failed", "One or more fields are invalid.", errors);
            }
        }
        return await next(context);
    }

    private static bool IsDto(Type type) => type.Namespace?.StartsWith("Otomo.", StringComparison.Ordinal) == true && type.IsClass;
}

public static class ValidationExtensions
{
    public static RouteHandlerBuilder WithValidation(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter<ValidationFilter>().ProducesValidationProblem();
}
