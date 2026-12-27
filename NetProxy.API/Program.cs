using Microsoft.AspNetCore.Mvc;
using NetProxy.Core;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWindowsService(options => options.ServiceName = "SQL Server NetProxy");

// Port: ASPNETCORE_URLS wins, otherwise APIPort from appsettings.json / environment (default 8080).
if (string.IsNullOrEmpty(builder.Configuration["urls"]) && string.IsNullOrEmpty(builder.Configuration["ASPNETCORE_URLS"]))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{builder.Configuration["APIPort"] ?? "8080"}");
}

builder.Services.AddControllers();
builder.Services.AddSingleton(sp => new ProxyManager(
    sp.GetRequiredService<ILoggerFactory>(),
    builder.Configuration[ProxyManager.ConnectionStringSetting]));

var app = builder.Build();

// Never leak stack traces or request details to callers, whatever the environment.
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new ProblemDetails
    {
        Status = StatusCodes.Status500InternalServerError,
        Title = "An unexpected error occurred."
    });
}));

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapControllers();

app.Run();

// Makes the entry point visible to WebApplicationFactory in the test project.
public partial class Program { }
