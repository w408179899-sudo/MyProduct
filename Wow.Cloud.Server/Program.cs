using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Wow.Cloud;
using Wow.Cloud.Server;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = CloudPlanProtocol.MaximumRequestBytes);
builder.Services.Configure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.XForwardedProto);
var clients = builder.Configuration.GetSection("Cloud:Clients").GetChildren()
    .ToDictionary(entry => entry.Key, entry => (entry.Value ?? "").Trim());
if (clients.Count == 0 || clients.Values.Any(token => token.Length < 32) ||
    clients.Values.Distinct(StringComparer.Ordinal).Count() != clients.Count)
    throw new InvalidOperationException("Configure a distinct Cloud:Clients token (at least 32 characters) for each client.");
var clientKeys = clients.Select(client => (client.Key, Hash(client.Value))).ToArray();
var allowLoopbackHttp = builder.Configuration.GetValue<bool>("Cloud:AllowLoopbackHttp");
var database = builder.Configuration["Cloud:Database"] ?? Path.Combine(AppContext.BaseDirectory, "data", "wow-cloud.db");
builder.Services.AddSingleton(new CloudPlanDatabase(database));

var app = builder.Build();
app.UseForwardedHeaders();
var plans = app.MapGroup("/" + CloudPlanProtocol.Path);
plans.AddEndpointFilter(async (context, next) =>
{
    var request = context.HttpContext.Request;
    if (!request.IsHttps && !(allowLoopbackHttp &&
        context.HttpContext.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var authorization) ||
        !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
        string.IsNullOrWhiteSpace(authorization.Parameter))
        return Results.Unauthorized();
    var key = Hash(authorization.Parameter);
    foreach (var (name, expected) in clientKeys)
    {
        if (!CryptographicOperations.FixedTimeEquals(key, expected)) continue;
        context.HttpContext.Items["client"] = name;
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(context);
    }
    return Results.Unauthorized();
});
plans.MapGet("", (CloudPlanDatabase store) => TypedResults.Ok(store.List()));
plans.MapGet("/{id:guid}", (Guid id, CloudPlanDatabase store) =>
    store.Get(id) is { } plan ? Results.Ok(plan) : Results.NotFound());
plans.MapGet("/{id:guid}/history", (Guid id, CloudPlanDatabase store) => TypedResults.Ok(store.History(id)));
plans.MapGet("/{id:guid}/history/{revision:long}", (Guid id, long revision, CloudPlanDatabase store) =>
    store.Get(id, revision) is { } plan ? Results.Ok(plan) : Results.NotFound());
plans.MapPut("/{id:guid}", (Guid id, CloudPlanWrite change, CloudPlanDatabase store, HttpContext context) =>
{
    var name = change.Name?.Trim();
    if (id == Guid.Empty || change.OperationId == Guid.Empty || change.ExpectedRevision < 0 ||
        name is not { Length: > 0 and <= CloudPlanProtocol.MaximumNameLength } || change.SchemaVersion < 1 ||
        change.Settings.ValueKind != JsonValueKind.Object)
        return Results.BadRequest();

    try { return Results.Ok(store.Save(id, change with { Name = name }, (string)context.Items["client"]!)); }
    catch (PlanConflict error) { return Results.Conflict(new { error = error.Message }); }
});
app.Run();

static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
