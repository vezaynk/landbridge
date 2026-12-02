using Landbridge.Contracts;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var app = builder.Build();
app.MapDefaultEndpoints();

// Toggleable between "ApproveAll" and "DenyAll".
// Remember: in Landbridge, DenyAll (approved = false) bubbles up as an Ask!
string currentMode = app.Configuration["Classifier:InitialMode"] ?? "ApproveAll";
ClassifyRequest? lastRequest = null;

app.MapGet("/mode", () =>
    Results.Json(new ClassifierModeDto(currentMode), LandbridgeJsonContext.Default.ClassifierModeDto));

app.MapPost("/mode", (ClassifierModeDto dto) =>
{
    if (!string.Equals(dto.Mode, "ApproveAll", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(dto.Mode, "DenyAll", StringComparison.OrdinalIgnoreCase))
    {
        return Results.BadRequest("Mode must be 'ApproveAll' or 'DenyAll'.");
    }

    currentMode = string.Equals(dto.Mode, "ApproveAll", StringComparison.OrdinalIgnoreCase)
        ? "ApproveAll"
        : "DenyAll";

    return Results.Json(new ClassifierModeDto(currentMode), LandbridgeJsonContext.Default.ClassifierModeDto);
});

app.MapGet("/last-request", () =>
    lastRequest is null
        ? Results.NoContent()
        : Results.Json(lastRequest, LandbridgeJsonContext.Default.ClassifyRequest));

app.MapPost("/classify", (ClassifyRequest req) =>
{
    lastRequest = req;
    bool approved = string.Equals(currentMode, "ApproveAll", StringComparison.OrdinalIgnoreCase);
    return Results.Json(new ClassifyResponse(approved), LandbridgeJsonContext.Default.ClassifyResponse);
});

app.Run();

public sealed class ClassifierHost;
