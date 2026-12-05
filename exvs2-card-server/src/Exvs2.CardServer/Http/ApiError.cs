using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Exvs2.CardServer.Http;

public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IResult Ok(object value) => Results.Json(value, Options);

    public static Task Error(HttpContext ctx, int status, string code, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = code, message }, Options));
    }

    public static async Task<T> Body<T>(HttpContext ctx) where T : class
    {
        if (ctx.Request.ContentLength is > 64 * 1024) throw new ApiException(413, "too_large", "The request body is too large.");
        try { return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, Options) ?? throw new JsonException("empty"); }
        catch (JsonException) { throw new ApiException(400, "bad_request", "The request body is not valid JSON for this call."); }
    }
}
