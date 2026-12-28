using System.Text.Json;
using System.Text.Json.Serialization;
using FlexyParse.Options;
using FlexyParse.Pipeline;
using FlexyParse.Recognition;
using FlexyParse.Storage;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using SharpCompress.Archives;

namespace FlexyParse.Hosting;

internal sealed class ConversionBatch : IDisposable
{
    private readonly bool _keepResults;
    public string Directory { get; }
    public List<UploadedFile> Files { get; } = [];
    public bool HasArchive { get; private set; }
    private int _entriesRead;
    public ConversionOptions Options { get; set; } = new();
    public string? SourceRequestPath { get; set; }

    public ConversionBatch(FlexyParseOptions settings)
    {
        _keepResults = settings.KeepResults;
        Directory = Path.Combine(settings.ResolveTempDirectory(), "upload-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
    }

public string NewPath() => Path.Combine(Directory, Guid.NewGuid().ToString("N"));

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz"
    };

    private static readonly HashSet<string> NativeInputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".md", ".markdown", ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".ico"
    };

    private static readonly HashSet<string> GotenbergInputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".dot", ".dotx", ".xls", ".xlsx", ".xlt", ".xltx", ".ppt", ".pptx", ".odp", ".ods", ".odt",
        ".html", ".htm", ".txt", ".rtf", ".csv"
    };

    public static async Task<ConversionBatch> ReadFilesAsync(HttpRequest request, FlexyParseOptions settings, CancellationToken token)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("Expected multipart/form-data.");
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).ToString();
        if (string.IsNullOrWhiteSpace(boundary))
        {
            throw Invalid("The multipart request has no boundary.");
        }

        var batch = new ConversionBatch(settings);
        try
        {
            var formats = new List<string>();
            bool? doOcr = null;
            string? ocrLanguage = null;
            string? imageExportMode = null;
            bool? includeImages = null;
            var reader = new MultipartReader(boundary, request.Body);
            MultipartSection? section;
            while ((section = await reader.ReadNextSectionAsync(token).ConfigureAwait(false)) is not null)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                {
                    throw Invalid("Invalid multipart field.");
                }

                var field = HeaderUtilities.RemoveQuotes(disposition.Name).ToString();
                if (field is not ("files" or "to_formats" or "do_ocr" or "ocr_language" or "image_export_mode" or "include_images"))
                {
                    // Drain ignored sections without buffering their values; normal resource limits still apply.
                    await LimitedStreamCopy.CopyAsync(section.Body, Stream.Null,
                        disposition.IsFileDisposition() ? settings.MaxUploadBytes : 16 * 1024, token).ConfigureAwait(false);
                    IgnoredConversionParameters.Log(request, field);
                    continue;
                }
                if (disposition.IsFileDisposition())
                {
                    if (field != "files")
                    {
                        throw Invalid("Files must be submitted in the 'files' field.");
                    }

                    batch.CheckCount(settings);
                    var name = FileNameSanitizer.Sanitize(HeaderUtilities.RemoveQuotes(
                        disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).ToString());
                    var path = batch.NewPath();
                    await using (var output = File.Create(path))
                    {
                        await LimitedStreamCopy.CopyAsync(section.Body, output, settings.MaxUploadBytes, token).ConfigureAwait(false);
                    }
                    await AddFileOrArchiveAsync(batch, new UploadedFile(name, path), settings, token).ConfigureAwait(false);
                }
                else
                {
                    using var buffer = new MemoryStream();
                    await LimitedStreamCopy.CopyAsync(section.Body, buffer, 16 * 1024, token).ConfigureAwait(false);
                    var value = System.Text.Encoding.UTF8.GetString(buffer.ToArray()).Trim();
                    switch (field)
                    {
                        case "to_formats":
                            if (formats.Count >= 3)
                            {
                                throw Invalid("Specify no more than three to_formats.");
                            }

                            formats.Add(value);
                            break;
                        case "do_ocr" when doOcr is null && bool.TryParse(value, out var parsed):
                            doOcr = parsed;
                            break;
                        case "ocr_language" when ocrLanguage is null:
                            ocrLanguage = value;
                            break;
                        case "image_export_mode" when imageExportMode is null:
                            imageExportMode = value;
                            break;
                        case "include_images" when includeImages is null && bool.TryParse(value, out var include):
                            includeImages = include;
                            break;
                        default:
                            throw Invalid($"Invalid or duplicate field: {field}.");
                    }
                }
            }

            if (batch.Files.Count == 0)
            {
                throw Invalid("Pass at least one document in the 'files' field.");
            }

            batch.Options = new ConversionOptions
            {
                ToFormats = formats.Count == 0 ? ["md"] : formats.ToArray(),
                DoOcr = doOcr ?? true,
                ImageExportMode = imageExportMode ?? "placeholder",
                IncludeImages = includeImages ?? true
            };
            if (ocrLanguage is not null)
            {
                batch.Options.OcrLanguage = ocrLanguage;
            }
            batch.Options.Validate();
            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    private static async Task AddFileOrArchiveAsync(ConversionBatch batch, UploadedFile file,
        FlexyParseOptions settings, CancellationToken token, int depth = 0)
    {
        if (!IsArchive(file.FileName))
        {
            batch.Files.Add(file);
            return;
        }

        if (depth >= 8)
        {
            throw Invalid("Nested archives are limited to eight levels.");
        }

        batch.HasArchive = true;
        var filesBeforeArchive = batch.Files.Count;
        try
        {
            using var source = File.OpenRead(file.Path);
            using var archive = ArchiveFactory.Open(source);
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (++batch._entriesRead > 10000)
                {
                    throw Invalid("Too many archive entries.");
                }
                if (entry.IsDirectory || entry.LinkTarget is not null) continue;

                var name = Path.GetFileName(entry.Key?.Replace('\\', '/'));
                if (archive.Type == SharpCompress.Common.ArchiveType.GZip && string.IsNullOrEmpty(name))
                {
                    name = file.FileName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
                        ? "contents.tar" : Path.GetFileNameWithoutExtension(file.FileName);
                }
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith("._", StringComparison.Ordinal)) continue;
                name = FileNameSanitizer.Sanitize(name);
                if (!IsSupportedInput(name, settings)) continue;
                if (entry.IsEncrypted) throw Invalid("Encrypted archives are not supported.");

                batch.CheckCount(settings);
                if (entry.Size > settings.MaxUploadBytes)
                {
                    throw new DocumentConversionException(ConversionStatus.PayloadTooLarge, "Archived file exceeds the allowed size.");
                }

                var path = batch.NewPath();
                await using (var input = entry.OpenEntryStream())
                await using (var output = File.Create(path))
                {
                    await LimitedStreamCopy.CopyAsync(input, output, settings.MaxUploadBytes, token).ConfigureAwait(false);
                }
                await AddFileOrArchiveAsync(batch, new UploadedFile(name, path), settings, token, depth + 1).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or ArgumentException
            or InvalidOperationException or SharpCompress.Common.SharpCompressException or NotSupportedException
            or System.Security.Cryptography.CryptographicException)
        {
            throw Invalid($"Unable to read archive '{file.FileName}'.");
        }
        finally
        {
            if (!batch._keepResults) TryDelete(file.Path);
        }

        if (depth == 0 && batch.Files.Count == filesBeforeArchive)
        {
            throw Invalid($"Archive '{file.FileName}' does not contain supported documents.");
        }
    }

    private static bool IsArchive(string fileName) => ArchiveExtensions.Contains(Path.GetExtension(fileName));

    private static bool IsSupportedInput(string fileName, FlexyParseOptions settings) =>
        NativeInputExtensions.Contains(Path.GetExtension(fileName))
        || (!string.IsNullOrWhiteSpace(settings.GotenbergUrl) && GotenbergInputExtensions.Contains(Path.GetExtension(fileName)))
        || IsArchive(fileName);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* Batch disposal retries directory cleanup. */ }
        catch (UnauthorizedAccessException) { /* Batch disposal retries directory cleanup. */ }
    }

    public void CheckCount(FlexyParseOptions settings)
    {
        if (Files.Count >= settings.MaxFilesPerRequest)
        {
            throw Invalid($"For one request, you can upload no more than {settings.MaxFilesPerRequest} documents.");
        }
    }

    public void Dispose()
    {
        if (!_keepResults)
        {
            DeleteDirectory(Directory);
        }
    }

    internal static void DeleteDirectory(string directory)
    {
        try
        {
            if (System.IO.Directory.Exists(directory))
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException) { /* Startup workspace sweep retries cleanup of locked files. */ }
        catch (UnauthorizedAccessException) { /* Startup workspace sweep retries cleanup. */ }
    }

    internal static DocumentConversionException Invalid(string message) => new(ConversionStatus.BadRequest, message);
}

internal sealed class ConversionOptions
{
    private string? _ocrLanguage;

    public string[] ToFormats { get; init; } = ["md"];
    public bool DoOcr { get; init; } = true;
    public string ImageExportMode { get; init; } = "placeholder";
    public bool IncludeImages { get; init; } = true;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnsupportedParameters { get; init; }

    // Methods keep derived values out of the JSON contract, including its ignored-property map.
    public ImageExportMode GetExportMode() => ImageExportMode switch
    {
        "placeholder" => Pipeline.ImageExportMode.Placeholder,
        "embedded" => Pipeline.ImageExportMode.Embedded,
        "referenced" => Pipeline.ImageExportMode.Referenced,
        _ => throw ConversionBatch.Invalid("image_export_mode only accepts placeholder, embedded, and referenced.")
    };
    public string? OcrLanguage
    {
        get => _ocrLanguage;
        set => _ocrLanguage = value ?? throw ConversionBatch.Invalid("ocr_language must be a non-empty supported language string.");
    }

    public IReadOnlyList<OutputFormat> GetFormats() => ToFormats.Select(value => value switch
    {
        "md" => OutputFormat.Markdown,
        "json" => OutputFormat.Json,
        "html" => OutputFormat.Html,
        _ => throw ConversionBatch.Invalid("to_formats only accepts md, json, and html.")
    }).Distinct().ToArray();

    public void Validate()
    {
        if (ToFormats is null || ToFormats.Length == 0 || ToFormats.Length > 3)
        {
            throw ConversionBatch.Invalid("Specify from one to three to_formats.");
        }

        _ = GetFormats();
        _ = GetExportMode();
        if (OcrLanguage is not null)
        {
            try
            {
                OcrLanguage = OcrLanguageProfiles.Normalize(OcrLanguage);
            }
            catch (ArgumentException exception)
            {
                throw ConversionBatch.Invalid(exception.Message);
            }
        }
    }
}

internal readonly record struct UploadedFile(string FileName, string Path);
