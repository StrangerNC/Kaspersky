/*
 * Проект написан в один для добавление в word
 */

using System.IO.Compression;
using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddSingleton<FileService>();
builder.Services.AddSingleton<ArchiveProcessManager>();
builder.Services.AddSingleton<ArchiveService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseMiddleware<RequestLoggingMiddleware>();
app.UseHttpsRedirection();
app.MapFileEndpoints();

app.Run();

enum ArchiveStatus
{
    Pending,
    Processing,
    Completed,
    Failed
}

class ArchiveProcess
{
    public List<string> FileNames { get; set; } = new();
    public ArchiveStatus Status { get; set; } = ArchiveStatus.Pending;
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public string? ArchivePath { get; set; }
}

class FileService
{
    private readonly string _filesDirectory;
    private readonly ILogger<FileService> _logger;

    public FileService(IConfiguration configuration, ILogger<FileService> logger)
    {
        _logger = logger;
        _filesDirectory = configuration["FilesDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "Files");
        if (!Directory.Exists(_filesDirectory))
        {
            Directory.CreateDirectory(_filesDirectory);
            _logger.LogInformation($"Directory created: {_filesDirectory}");
        }
    }

    public List<string> GetAllFiles()
    {
        try
        {
            List<string> files = Directory.GetFiles(_filesDirectory).Select(Path.GetFileName).ToList();
            _logger.LogInformation($"Get all files, file's count: {files.Count}");
            return files;
        }
        catch (Exception e)
        {
            _logger.LogError(e, $"Error while getting all files.");
            throw;
        }
    }

    public bool FileExists(string fileName)
    {
        return File.Exists(Path.Combine(_filesDirectory, fileName));
    }

    public string GetFilePath(string fileName)
    {
        return Path.Combine(_filesDirectory, fileName);
    }

    public string GetFilesDirectory()
    {
        return _filesDirectory;
    }
}

class ArchiveProcessManager
{
    private readonly Dictionary<int, ArchiveProcess> _processes = new();
    private readonly object _lockObject = new();

    public int CreateProcess(List<string> fileNames)
    {
        int id = GenerateId(fileNames);
        if (_processes.ContainsKey(id))
            return id;

        ArchiveProcess process = new ArchiveProcess()
        {
            FileNames = fileNames
        };
        lock (_lockObject)
            _processes[id] = process;

        return id;
    }

    public ArchiveProcess? GetProcess(int id)
    {
        lock (_lockObject)
        {
            return _processes.GetValueOrDefault(id);
        }
    }

    public void UpdateProcessStatus(int id, ArchiveStatus status, string? archivePath = null,
        string? errorMessage = null)
    {
        lock (_lockObject)
        {
            if (_processes.TryGetValue(id, out var process))
            {
                process.Status = status;
                if (status == ArchiveStatus.Completed)
                    process.CompletedAt = DateTime.UtcNow;
                if (archivePath != null)
                    process.ArchivePath = archivePath;
                if (errorMessage != null)
                    process.Error = errorMessage;
            }
        }
    }

    public bool ProcessExists(int id)
    {
        lock (_lockObject)
        {
            return _processes.ContainsKey(id);
        }
    }

    private int GenerateId(List<string> files)
    {
        string fileNames = String.Join("", files);
        using (SHA256 sha256 = SHA256.Create())
        {
            byte[] hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(fileNames));
            return (int)BitConverter.ToUInt32(hash, 0);
        }
    }
}

class ArchiveService
{
    private readonly FileService _fileService;
    private readonly ArchiveProcessManager _processManager;
    private readonly ILogger<ArchiveService> _logger;
    private readonly string _archivesDirectory;

    public ArchiveService(FileService fileService, ArchiveProcessManager processManager, IConfiguration configuration,
        ILogger<ArchiveService> logger)
    {
        _fileService = fileService;
        _processManager = processManager;
        _logger = logger;
        _archivesDirectory = configuration["ArchivesDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "Archives");
        if (!Directory.Exists(_archivesDirectory))
        {
            Directory.CreateDirectory(_archivesDirectory);
            _logger.LogInformation($"Directory created: {_archivesDirectory}");
        }
    }

    public async Task ProcessArchiveAsync(int id)
    {
        try
        {
            List<string> fileNames = _processManager.GetProcess(id).FileNames;
            _processManager.UpdateProcessStatus(id, ArchiveStatus.Processing);
            _logger.LogInformation($"Start processing. Id: {id}, File count: {fileNames.Count}");
            List<string> nonExistentFiles = fileNames.Where(f => !_fileService.FileExists(f)).ToList();
            if (nonExistentFiles.Any())
            {
                string errorMessage = $"Files not found: {string.Join(" ", nonExistentFiles)}";
                _logger.LogWarning($"Validation error. Id: {id} Error {errorMessage}");
                _processManager.UpdateProcessStatus(id, ArchiveStatus.Failed, errorMessage: errorMessage);
                return;
            }

            string archiveFileName = $"archive_{id}.zip";
            string archivePath = Path.Combine(_archivesDirectory, archiveFileName);
            using (ZipArchive zipArchive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (var fileName in fileNames)
                {
                    string filePath = _fileService.GetFilePath(fileName);
                    await zipArchive.CreateEntryFromFileAsync(filePath, fileName);
                }
            }

            _logger.LogInformation($"Archive created successfully. Id: {id} ArchivePath: {archivePath}");
            _processManager.UpdateProcessStatus(id, ArchiveStatus.Completed, archivePath: archivePath);
        }
        catch (Exception e)
        {
            _logger.LogError(e, $"Error while creating archive. Id: {id}");
            _processManager.UpdateProcessStatus(id, ArchiveStatus.Failed, errorMessage: e.Message);
        }
    }

    public FileStream? GetArchiveStream(int id)
    {
        try
        {
            ArchiveProcess? process = _processManager.GetProcess(id);
            if (process == null)
            {
                _logger.LogWarning($"Process is not found. Id: {id}");
                return null;
            }

            _logger.LogInformation($"Archive is ready for downloading. Id: {id} Archive: {process.ArchivePath}");
            return new FileStream(process.ArchivePath, FileMode.Open, FileAccess.Read);
        }
        catch (Exception e)
        {
            _logger.LogError(e, $"Error trying open archive. Id {id}");
            throw;
        }
    }
}

class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
{
    private readonly RequestDelegate _next = next;
    private readonly ILogger<RequestLoggingMiddleware> _logger = logger;

    public async Task Invoke(HttpContext context)
    {
        string timestamp = DateTime.UtcNow.ToString("yyy-MM-dd HH:mm:ss.ff"),
            method = context.Request.Method,
            path = context.Request.Path,
            query = context.Request.QueryString.ToString();
        _logger.LogInformation($"[{timestamp}] {method} {path}{query}");
        await _next(context);
        timestamp = DateTime.UtcNow.ToString("yyy-MM-dd HH:mm:ss.ff");
        string statusCode = context.Response.StatusCode.ToString();
        _logger.LogInformation($"[{timestamp}] Response: {statusCode}");
    }
}

public static class FileEndpoints
{
    public static void MapFileEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/files");
        group.MapGet("/list", GetFiles);
        group.MapPost("/archive/init", InitializeArchive);
        group.MapGet("/archive/status/{id}", GetArchiveStatus);
        group.MapGet("/archive/download/{id}", DownloadArchive);
    }

    static IResult GetFiles(
        FileService fileService,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("FileEndpoints");
        try
        {
            List<string> files = fileService.GetAllFiles();
            return Results.Ok(files);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error getting files");
            return Results.StatusCode(500);
        }
    }

    static IResult InitializeArchive(
        List<string> fileNames,
        FileService fileService,
        ArchiveService archiveService,
        ArchiveProcessManager processManager,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("FileEndpoints");
        try
        {
            if (fileNames == null || !fileNames.Any())
            {
                logger.LogWarning("Initializing archive with empty filename list");
                return Results.BadRequest("Initializing archive with empty filename list");
            }

            var nonExistentFiles = fileNames.Where(f => !fileService.FileExists(f)).ToList();
            if (nonExistentFiles.Any())
            {
                logger.LogWarning(
                    $"Initializing archive with non existent files: {string.Join(" ", nonExistentFiles)}");
                return Results.BadRequest(
                    $"Initializing archive with non existent files: {string.Join(" ", nonExistentFiles)}");
            }

            int id = processManager.CreateProcess(fileNames);
            logger.LogInformation($"Initialized archive process. Id: {id}");
            _ = archiveService.ProcessArchiveAsync(id);
            return Results.Ok(id);
        }
        catch (Exception e)
        {
            logger.LogError(e, $"Error initializing archive");
            return Results.StatusCode(500);
        }
    }

    static IResult GetArchiveStatus(int id,
        ArchiveProcessManager processManager,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("FileEndpoints");
        try
        {
            ArchiveProcess? process = processManager.GetProcess(id);
            if (process == null)
            {
                logger.LogWarning($"Process is not found. Id: {id}");
                return Results.BadRequest($"Process is not found. Id: {id}");
            }

            logger.LogInformation($"Getting archive status code. Id: {id}");
            return Results.Ok(process.Status.ToString());
        }
        catch (Exception e)
        {
            logger.LogError(e, $"Error getting status code. Id: {id}");
            return Results.StatusCode(500);
        }
    }

    static IResult DownloadArchive(
        int id,
        ArchiveProcessManager processManager,
        ArchiveService archiveService,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("FileEndpoints");
        try
        {
            ArchiveProcess? process = processManager.GetProcess(id);
            if (process == null)
            {
                logger.LogWarning($"Process is not found. Id: {id}");
                return Results.BadRequest($"Process is not found. Id: {id}");
            }

            if (process.Status != ArchiveStatus.Completed || process.ArchivePath == null)
            {
                logger.LogWarning($"Archive is not ready");
                return Results.BadRequest($"Archive is not ready");
            }

            var fileStream = archiveService.GetArchiveStream(id);
            if (fileStream == null)
            {
                logger.LogWarning($"Archive is not found");
                return Results.BadRequest($"Archive is not fount");
            }

            string fileName = fileStream.Name;
            logger.LogInformation($"Sending archive. Id: {id}");
            return Results.File(fileStream, "application/zip", fileName);
        }
        catch (Exception e)
        {
            logger.LogError(e, $"Error streaming archive. Id: {id}");
            return Results.StatusCode(500);
        }
    }
}