using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi.Models;
using PhaseLab.Api;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace PhaseLab.Api.Host;

public sealed class PhaseLabApiHost : IAsyncDisposable
{
    private WebApplication? _app;

    public async Task StartAsync(IModuleApiRegistry registry, PhaseLabApiOptions options, CancellationToken cancellationToken = default)
    {
        if (_app is not null)
        {
            return;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(PhaseLabApiHost).Assembly.FullName,
            Args = Array.Empty<string>()
        });

        builder.WebHost.UseUrls($"http://127.0.0.1:{options.Port}");
        builder.Services.AddSingleton(registry);
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(swagger =>
        {
            swagger.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "PhaseLab API",
                Version = "v1",
                Description = "Localhost REST API for PhaseLab measurement modules."
            });
            swagger.DocumentFilter<SnapshotSchemaDocumentFilter>(registry);
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (ModuleApiException ex)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = ex.StatusCode;
                    await context.Response.WriteAsJsonAsync(new { detail = ex.Message });
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = 499;
                }
            }
            catch (Exception ex)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await context.Response.WriteAsJsonAsync(new { detail = ex.Message });
                }
            }
        });
        MapRoutes(app);
        app.UseSwagger(options => options.RouteTemplate = "openapi/{documentName}.json");
        app.UseSwaggerUI(swagger =>
        {
            swagger.SwaggerEndpoint("/openapi/v1.json", "PhaseLab API v1");
            swagger.RoutePrefix = "docs";
        });

        try
        {
            await app.StartAsync(cancellationToken);
            _app = app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_app is null)
        {
            return;
        }

        await _app.StopAsync(cancellationToken);
        await _app.DisposeAsync();
        _app = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private static void MapRoutes(WebApplication app)
    {
        app.MapGet("/api", (IModuleApiRegistry registry) =>
            Results.Ok(new AppInfoDto
            {
                Name = "PhaseLab",
                ApiVersion = "v1",
                ModuleIds = registry.Modules.Select(m => m.Id).ToList()
            }))
            .Produces<AppInfoDto>(StatusCodes.Status200OK)
            .WithName("GetAppInfo")
            .WithTags("App");

        app.MapGet("/api/modules", (IModuleApiRegistry registry) =>
            Results.Ok(registry.Modules.Select(m => m.GetInfo()).ToList()))
            .Produces<IReadOnlyList<ModuleInfoDto>>(StatusCodes.Status200OK)
            .WithName("ListModules")
            .WithTags("Modules");

        app.MapGet("/api/modules/{moduleId}", (string moduleId, IModuleApiRegistry registry) =>
            Results.Ok(registry.GetRequired(moduleId).GetInfo()))
            .Produces<ModuleInfoDto>(StatusCodes.Status200OK)
            .WithName("GetModule")
            .WithTags("Modules");

        app.MapGet("/api/modules/{moduleId}/status", (string moduleId, IModuleApiRegistry registry) =>
            Results.Ok(registry.GetRequired(moduleId).GetStatus()))
            .Produces<ModuleStatusDto>(StatusCodes.Status200OK)
            .WithName("GetModuleStatus")
            .WithTags("Modules");

        app.MapGet("/api/modules/{moduleId}/snapshot", (string moduleId, IModuleApiRegistry registry) =>
            Results.Ok(registry.GetRequired(moduleId).GetSnapshot()))
            .Produces<ModuleSnapshotDto>(StatusCodes.Status200OK)
            .WithName("GetModuleSnapshot")
            .WithTags("Modules");

        app.MapGet("/api/modules/{moduleId}/devices", (string moduleId, IModuleApiRegistry registry) =>
            Results.Ok(registry.GetRequired(moduleId).ListDevices()))
            .Produces<IReadOnlyList<AudioDeviceDto>>(StatusCodes.Status200OK)
            .WithName("ListModuleDevices")
            .WithTags("Devices");

        app.MapPost("/api/modules/{moduleId}/devices/refresh", (string moduleId, IModuleApiRegistry registry) =>
        {
            registry.GetRequired(moduleId).RefreshDevices();
            return Results.Ok(new ActionResultDto { Status = "refreshed" });
        })
            .Produces<ActionResultDto>(StatusCodes.Status200OK)
            .WithName("RefreshModuleDevices")
            .WithTags("Devices");

        app.MapPost("/api/modules/{moduleId}/capture/start", async (
            string moduleId,
            IModuleApiRegistry registry,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CaptureRequestDto? request,
            CancellationToken cancellationToken) =>
        {
            var target = registry.GetRequired(moduleId);
            foreach (var other in registry.Modules)
            {
                if (string.Equals(other.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (other.GetStatus().Capturing)
                {
                    throw new ModuleApiException(
                        $"Cannot start '{target.Id}' capture while '{other.Id}' capture is running. Stop '{other.Id}' first.",
                        409);
                }
            }

            await target.StartCaptureAsync(request, cancellationToken);
            return Results.Ok(new ActionResultDto { Status = "started" });
        })
            .Produces<ActionResultDto>(StatusCodes.Status200OK)
            .WithName("StartCapture")
            .WithTags("Capture");

        app.MapPost("/api/modules/{moduleId}/capture/stop", (string moduleId, IModuleApiRegistry registry) =>
        {
            registry.GetRequired(moduleId).StopCapture();
            return Results.Ok(new ActionResultDto { Status = "stopped" });
        })
            .Produces<ActionResultDto>(StatusCodes.Status200OK)
            .WithName("StopCapture")
            .WithTags("Capture");

        app.MapPost("/api/modules/{moduleId}/actions/{actionId}", (
            string moduleId,
            string actionId,
            IModuleApiRegistry registry) =>
        {
            var result = registry.GetRequired(moduleId).ExecuteAction(actionId);
            return Results.Ok(result);
        })
            .Produces<ActionResultDto>(StatusCodes.Status200OK)
            .WithName("ExecuteModuleAction")
            .WithTags("Actions");
    }
}

public sealed class PhaseLabApiOptions
{
    public int Port { get; init; } = 8787;
}

internal sealed class SnapshotSchemaDocumentFilter : IDocumentFilter
{
    private readonly IModuleApiRegistry _registry;

    public SnapshotSchemaDocumentFilter(IModuleApiRegistry registry) => _registry = registry;

    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        var dataSchemas = new List<OpenApiSchema>();
        foreach (var module in _registry.Modules)
        {
            if (module.SnapshotDataType is null)
            {
                continue;
            }

            var schema = context.SchemaGenerator.GenerateSchema(module.SnapshotDataType, context.SchemaRepository);
            dataSchemas.Add(schema);
        }

        if (dataSchemas.Count == 0)
        {
            return;
        }

        if (context.SchemaRepository.Schemas.TryGetValue(nameof(ModuleSnapshotDto), out var snapshotSchema) &&
            snapshotSchema.Properties.TryGetValue("data", out _))
        {
            snapshotSchema.Properties["data"] = new OpenApiSchema
            {
                OneOf = dataSchemas,
                Nullable = true,
                Description = "Module-specific snapshot payload."
            };
        }
    }
}
