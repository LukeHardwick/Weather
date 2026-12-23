using Microsoft.EntityFrameworkCore;
using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Weather.Data;
using Weather.Ingest;

var inputDir = new Argument<DirectoryInfo>("input-dir") { Description = "Local Met Office NetCDF directory." };
inputDir.AcceptExistingOnly();
var day = new Option<string>("--day") { Description = "Require all four UTC reference cycles for yyyyMMdd." };
var subset = new Option<bool>("--subset") { Description = "Allow partial input and configured lead/parameter filters." };
var correct = new Option<bool>("--correct") { Description = "Accept changed source revisions in the selected input." };
var report = new Option<FileInfo>("--report") { Description = "Save a new JSON summary outside the source directory." };
var sample = new Option<int?>("--files") { Description = "Randomly inspect up to N files (default 40)." };
var all = new Option<bool>("--all") { Description = "Inspect every selected file in deterministic order." };

var ingest = new Command("ingest", "Load validated local files.") { inputDir, day, subset, correct, report };
var verify = new Command("verify", "Compare stored tiles with the original files.") { inputDir, day, subset, sample, all };
var audit = new Command("audit-input", "Check all four drops without a database. Requires --day.") { inputDir, day };
foreach (var command in new[] { ingest, verify, audit })
{
    command.SetAction((result, token) => ExecuteCommandAsync(command, result, token));
}

return await new RootCommand("Met Office NetCDF to PostgreSQL ingest.") { ingest, verify, audit }.Parse(args).InvokeAsync();

async Task<int> ExecuteCommandAsync(Command command, ParseResult result, CancellationToken commandToken)
{
    var date = result.GetValue(day);
    DateOnly? requested = null;
    if (date is not null || command == audit)
    {
        if (!DateOnly.TryParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            Console.Error.WriteLine("Specify --day yyyyMMdd for the UTC reference day.");
            return ExitCode.InvalidInput;
        }

        requested = parsed;
    }

    var scope = new InputScope(command != audit && result.GetValue(subset), requested, command == ingest && result.GetValue(correct));
    int? sampleFiles = null;
    if (command == verify)
    {
        var count = result.GetValue(sample);
        var full = result.GetValue(all);
        if (count is <= 0 || (full && count.HasValue))
        {
            Console.Error.WriteLine("Choose --all or a positive --files count.");
            return ExitCode.InvalidInput;
        }

        sampleFiles = full ? null : count ?? 40;
    }

    var dir = result.GetValue(inputDir)!.FullName;
    var output = command == ingest ? result.GetValue(report) : null;
    if (output is not null && (output.FullName.StartsWith(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase) || output.Exists || output.Extension != ".json" || output.Directory?.Exists != true))
    {
        Console.Error.WriteLine("Choose a new .json report path in an existing directory outside the input.");
        return ExitCode.InvalidInput;
    }

    try
    {
        using var host = BuildHost(command != audit);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(commandToken, lifetime.ApplicationStopping);
        var ct = stopping.Token;
        await host.StartAsync(ct);
        if (command != audit && !await ValidateSchemaAsync(host.Services, ct))
        {
            Console.Error.WriteLine("Unknown, old or pending weather schema. Deploy Weather.Data migrations separately to a fresh PostgreSQL 17 database.");
            return ExitCode.UnsupportedSchema;
        }

        var options = host.Services.GetRequiredService<IOptions<IngestOptions>>().Value;
        var plan = await InputPlanner.InspectAsync(dir, options, scope, sampleFiles, ct);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode = scope.Subset ? "subset" : "operational",
            runs = plan.Runs.Select(r => new { r.Dataset, r.Coverage, r.ReferenceTime, expected = r.Expected.Count, selected = r.Files.Length }),
            bytes = plan.Revisions.Values.Sum(r => r.Stamp.Length),
            metadataSeconds = plan.MetadataTime.TotalSeconds,
            sha256Seconds = plan.DigestTime.TotalSeconds
        }));
        if (command == audit)
        {
            return ExitCode.Success;
        }

        if (command == verify)
        {
            var verifier = host.Services.GetRequiredService<Verifier>();
            var verified = await verifier.RunAsync(plan, scope.Subset, ct);
            return verified ? ExitCode.Success : ExitCode.VerificationMismatch;
        }

        var worker = host.Services.GetRequiredService<Ingester>();
        try
        {
            var summaries = await worker.RunAsync(plan, scope, ct);
            ct.ThrowIfCancellationRequested();
            return ExitCode.DetermineExitCode(summaries, scope.Subset);
        }
        finally
        {
            await WriteReportAsync(worker.Summaries, output);
        }
    }
    catch (InputException ex)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(ex.Issues));
        return ex.Issues.All(i => i.Kind is "missing" or "missing-cycle") ? ExitCode.Incomplete : ExitCode.InvalidInput;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Cancelled. Replay the selection to resume committed progress.");
        return ExitCode.Cancelled;
    }
    catch (Exception ex) when (ex is Npgsql.NpgsqlException or DbUpdateException or TimeoutException)
    {
        Console.Error.WriteLine($"Database operation failed ({ex.GetType().Name}). Check connectivity and replay to reconcile commits.");
        return ExitCode.Database;
    }
    catch (Exception ex)
    {
        // Provider exception messages can contain connection details.
        Console.Error.WriteLine($"Command failed ({ex.GetType().Name}). Check configuration, input and report path.");
        return ExitCode.Processing;
    }
}

static async Task<bool> ValidateSchemaAsync(IServiceProvider services, CancellationToken ct)
{
    var factory = services.GetRequiredService<IDbContextFactory<WeatherDbContext>>();
    await using var db = await factory.CreateDbContextAsync(ct);
    return await db.HasCurrentSchemaAsync(ct);
}

static async Task WriteReportAsync(List<IngestSummary> summaries, FileInfo? output)
{
    if (summaries.Count == 0)
    {
        return;
    }

    var json = JsonSerializer.Serialize(summaries);
    Console.WriteLine(json);
    if (output is not null)
    {
        await using var stream = output.Open(FileMode.CreateNew, FileAccess.Write);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(json);
    }
}

static IHost BuildHost(bool database)
{
    // Content root = the app folder, so appsettings.json is found whichever folder the tool is run from.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
    builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
    builder.Logging.AddFilter("Npgsql", LogLevel.None);
    builder.Logging.AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "HH:mm:ss ";
    });
    if (database)
    {
        builder.Services.AddWeatherData(builder.Configuration);
        builder.Services.AddTransient<Ingester>();
        builder.Services.AddTransient<Verifier>();
    }

    builder.Services.AddOptions<IngestOptions>()
        .BindConfiguration(IngestOptions.Section)
        .ValidateDataAnnotations()
        .ValidateOnStart();
    return builder.Build();
}
