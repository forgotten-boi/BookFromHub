using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient("github", (sp, client) =>
{
    client.DefaultRequestHeaders.Add("User-Agent", "BookFromHub/1.0");
    client.DefaultRequestHeaders.Add("Accept", "application/vnd.github.v3+json");

    // Optional token to raise rate limit from 60 → 5 000 req/hr
    var token = sp.GetRequiredService<IConfiguration>()["GitHub:Token"];
    if (!string.IsNullOrWhiteSpace(token))
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {token}");
});

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/generate", async (GenerateRequest req, IHttpClientFactory httpClientFactory) =>
{
    // Step 1: Parse repo URL
    if (string.IsNullOrWhiteSpace(req.RepoUrl))
        return Results.BadRequest("repoUrl is required.");

    string owner, repo;
    try
    {
        var uri = new Uri(req.RepoUrl.Trim().TrimEnd('/'));
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2)
            return Results.BadRequest("Invalid GitHub repository URL.");
        owner = segments[0];
        if(segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            repo = segments[1].Substring(0, segments[1].Length - 4);
        else
            repo = segments[1];

    }
    catch
    {
        return Results.BadRequest("Invalid GitHub repository URL.");
    }

    var http = httpClientFactory.CreateClient("github");
    http.DefaultRequestHeaders.UserAgent.ParseAdd("BookFromHub-App");

    // Step 2: Call GitHub API to list repo contents
    List<GitHubFile> mdFiles;
    try
    {
        var apiUrl = $"https://api.github.com/repos/{owner}/{repo}/contents";
        var response = await http.GetAsync(apiUrl);

        if ((int)response.StatusCode == 429 ||
            (response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
             response.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) &&
             rem.FirstOrDefault() == "0"))
        {
            return Results.Problem(RateLimitMessage(response), statusCode: 429);
        }

        if (!response.IsSuccessStatusCode)
            return Results.Problem($"GitHub API error: {response.StatusCode}", statusCode: 500);

        var json = await response.Content.ReadAsStringAsync();
        var allFiles = JsonSerializer.Deserialize<List<GitHubFile>>(json, JsonOptions.Default) ?? [];
        mdFiles = allFiles
            .Where(f => f.Type == "file" && f.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
    catch (Exception ex)
    {
        return Results.Problem($"Failed to fetch repository contents: {ex.Message}", statusCode: 500);
    }

    if (mdFiles.Count == 0)
        return Results.BadRequest("No markdown (.md) files found in the repository root.");

    // Step 3 & 4: Download and sort alphabetically
    mdFiles = [.. mdFiles.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];

    var contentParts = new List<string>();
    foreach (var file in mdFiles)
    {
        if (string.IsNullOrEmpty(file.DownloadUrl))
            continue;
        try
        {
            var content = await http.GetStringAsync(file.DownloadUrl);
            contentParts.Add(content);
        }
        catch (Exception ex)
        {
            return Results.Problem($"Failed to download {file.Name}: {ex.Message}", statusCode: 500);
        }
    }

    if (contentParts.Count == 0)
        return Results.BadRequest("No downloadable markdown files found.");

    // Step 5: Concatenate with page breaks
   // var combined = string.Join("\n\n\\newpage\n\n", contentParts);
    // Wrap page breaks in LaTeX raw blocks so Pandoc interprets them safely
    var combined = string.Join("\n\n```{=latex}\n\\newpage\n```\n\n", contentParts);
    // Step 6: Write to temp file
    var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(tempDir);
    var mdPath = Path.Combine(tempDir, "book.md");
    var pdfPath = Path.Combine(tempDir, "book.pdf");

    try
    {
        await File.WriteAllTextAsync(mdPath, combined, Encoding.UTF8);
       
        // Step 7: Run Pandoc
       // Step 7: Run Pandoc
var headerIncludes = $"\\usepackage{{fancyhdr}} \\pagestyle{{fancy}} \\fancyhf{{}} \\fancyhead[L]{{{repo}}} \\fancyhead[R]{{\\leftmark}} \\fancyfoot[C]{{\\thepage}}";

var psi = new ProcessStartInfo
{
    FileName = "pandoc",
    Arguments = string.Join(" ", new[] {
        $"\"{mdPath}\"",
        $"-o \"{pdfPath}\"",
        "--standalone",
        "--toc",
        "--toc-depth=3",
        "--number-sections",
        "--top-level-division=chapter",
        "--pdf-engine=xelatex",
        "-V documentclass=book",
        "-V classoption=openany",
        "-V geometry:margin=1in",
        "-V papersize=a4",
        "-V fontsize=11pt",
        $"-V header-includes=\"{headerIncludes}\"", // Added spaces between commands
        "-V mainfont=\"TeX Gyre Pagella\"",
        "-V monofont=\"JetBrains Mono\"",
        "-V colorlinks=true",
        "-V linkcolor=blue",
        "-V urlcolor=blue"
    }),
    RedirectStandardError = true,
    UseShellExecute = false,
    CreateNoWindow = true
};
            // Arguments = $"\"{mdPath}\" -o \"{pdfPath}\" --toc",

        using var process = Process.Start(psi)
            ?? throw new Exception("Failed to start pandoc process.");
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
            return Results.Problem($"Pandoc failed: {stderr}", statusCode: 500);

        // Step 8: Return PDF
        var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
        return Results.File(pdfBytes, "application/pdf", $"{repo}-book.pdf");
    }
    catch (Exception ex)
    {
        return Results.Problem($"PDF generation failed: {ex.Message}", statusCode: 500);
    }
    finally
    {
        try { Directory.Delete(tempDir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
});

// Upload endpoint: accepts a .md or .docx file and returns a PDF
app.MapPost("/upload", async (HttpRequest request) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest("Request must be multipart/form-data.");

    IFormFile? file;
    try
    {
        var form = await request.ReadFormAsync();
        file = form.Files.GetFile("file");
    }
    catch (Exception ex)
    {
        return Results.BadRequest($"Failed to read form: {ex.Message}");
    }

    if (file == null || file.Length == 0)
        return Results.BadRequest("No file uploaded.");

    // Use Path.GetFileName to strip any directory components, then validate the extension
    var originalName = Path.GetFileName(file.FileName);
    if (string.IsNullOrWhiteSpace(originalName))
        return Results.BadRequest("Invalid file name.");

    var ext = Path.GetExtension(originalName).ToLowerInvariant();
    if (ext != ".md" && ext != ".docx")
        return Results.BadRequest("Only .md and .docx files are supported.");

    var baseName = SanitizeBaseName(Path.GetFileNameWithoutExtension(originalName));
    var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(tempDir);
    var inputPath = Path.Combine(tempDir, baseName + ext);
    var pdfPath = Path.Combine(tempDir, baseName + ".pdf");

    try
    {
        using (var fs = File.Create(inputPath))
            await file.CopyToAsync(fs);

        var (exitCode, stderr) = await RunPandocAsync(inputPath, pdfPath, baseName, ext);
        if (exitCode != 0)
            return Results.Problem($"Pandoc failed: {stderr}", statusCode: 500);

        var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
        return Results.File(pdfBytes, "application/pdf", $"{baseName}.pdf");
    }
    catch (Exception ex)
    {
        return Results.Problem($"PDF generation failed: {ex.Message}", statusCode: 500);
    }
    finally
    {
        try { Directory.Delete(tempDir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
});

// Convert-URL endpoint: downloads a .md or .docx file from a URL and returns a PDF
app.MapPost("/convert-url", async (ConvertUrlRequest req, IHttpClientFactory httpClientFactory) =>
{
    if (string.IsNullOrWhiteSpace(req.FileUrl))
        return Results.BadRequest("fileUrl is required.");

    if (!Uri.TryCreate(req.FileUrl.Trim(), UriKind.Absolute, out var uri) ||
        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        return Results.BadRequest("Invalid URL. Only http and https URLs are supported.");

    if (IsPrivateOrLocalAddress(uri))
        return Results.BadRequest("Requests to private or local addresses are not allowed.");

    // Extract and validate the filename from the URL path
    var rawFileName = Path.GetFileName(uri.AbsolutePath);
    if (string.IsNullOrWhiteSpace(rawFileName))
        rawFileName = "document.md";

    var ext = Path.GetExtension(rawFileName).ToLowerInvariant();
    if (ext == ".markdown") ext = ".md";
    if (ext != ".md" && ext != ".docx")
        return Results.BadRequest("URL must point to a .md, .markdown, or .docx file.");

    byte[] fileBytes;
    try
    {
        var http = httpClientFactory.CreateClient();
        fileBytes = await http.GetByteArrayAsync(uri);
    }
    catch (Exception ex)
    {
        return Results.Problem($"Failed to download file: {ex.Message}", statusCode: 500);
    }

    var baseName = SanitizeBaseName(Path.GetFileNameWithoutExtension(rawFileName));
    var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(tempDir);
    var inputPath = Path.Combine(tempDir, baseName + ext);
    var pdfPath = Path.Combine(tempDir, baseName + ".pdf");

    try
    {
        await File.WriteAllBytesAsync(inputPath, fileBytes);

        var (exitCode, stderr) = await RunPandocAsync(inputPath, pdfPath, baseName, ext);
        if (exitCode != 0)
            return Results.Problem($"Pandoc failed: {stderr}", statusCode: 500);

        var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
        return Results.File(pdfBytes, "application/pdf", $"{baseName}.pdf");
    }
    catch (Exception ex)
    {
        return Results.Problem($"PDF generation failed: {ex.Message}", statusCode: 500);
    }
    finally
    {
        try { Directory.Delete(tempDir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
});

app.Run();

static string RateLimitMessage(HttpResponseMessage response)
{
    var resetMsg = string.Empty;
    if (response.Headers.TryGetValues("X-RateLimit-Reset", out var vals) &&
        long.TryParse(vals.FirstOrDefault(), out var ts))
    {
        resetMsg = $" Resets at {DateTimeOffset.FromUnixTimeSeconds(ts):HH:mm:ss} UTC.";
    }
    return $"GitHub API rate limit exceeded.{resetMsg} Provide a GitHub token via the GitHub__Token environment variable to increase the limit.";
}

static string RemoveUnsupportedUnicode(string input)
{
    return string.Concat(input.Where(c =>
        !char.IsSurrogate(c) &&
        (c <= 0xFFFF)));
}

static string SanitizeBaseName(string baseName)
{
    // Keep only letters, digits, spaces, hyphens and underscores; replace everything else with '_'
    var safe = string.Concat(baseName.Select(c =>
        char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' ? c : '_')).Trim();
    return string.IsNullOrEmpty(safe) ? "document" : safe;
}

static bool IsPrivateOrLocalAddress(Uri uri)
{
    var host = uri.Host.ToLowerInvariant();

    // Block hostname-based loopback and unspecified
    if (host == "localhost" || host == "0.0.0.0" || host == "::")
        return true;

    if (System.Net.IPAddress.TryParse(host, out var ip))
    {
        // Normalize IPv4-mapped IPv6 to plain IPv4
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
        {
            // 0.x.x.x unspecified
            if (bytes[0] == 0) return true;
            // 127.x.x.x loopback
            if (bytes[0] == 127) return true;
            // 10.x.x.x private
            if (bytes[0] == 10) return true;
            // 172.16-31.x.x private
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            // 192.168.x.x private
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            // 169.254.x.x link-local (AWS metadata etc.)
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            // 224.0.0.0/4 multicast
            if (bytes[0] >= 224 && bytes[0] <= 239) return true;
            // 255.x.x.x broadcast
            if (bytes[0] == 255) return true;
        }
        else if (bytes.Length == 16)
        {
            // :: (unspecified) and ::1 (loopback)
            if (ip.Equals(System.Net.IPAddress.IPv6Any) || ip.Equals(System.Net.IPAddress.IPv6Loopback)) return true;
            // fc00::/7 unique local
            if ((bytes[0] & 0xFE) == 0xFC) return true;
            // fe80::/10 link-local
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
            // ff00::/8 multicast
            if (bytes[0] == 0xFF) return true;
        }
    }

    return false;
}

static async Task<(int exitCode, string stderr)> RunPandocAsync(
    string inputPath, string pdfPath, string docTitle, string ext)
{
    // Use ArgumentList (not Arguments string) to avoid shell injection
    var psi = new ProcessStartInfo
    {
        FileName = "pandoc",
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    psi.ArgumentList.Add(inputPath);
    psi.ArgumentList.Add("-o");
    psi.ArgumentList.Add(pdfPath);
    psi.ArgumentList.Add("--standalone");
    psi.ArgumentList.Add("--toc");
    psi.ArgumentList.Add("--toc-depth=3");
    psi.ArgumentList.Add("--pdf-engine=xelatex");
    psi.ArgumentList.Add("-V");
    psi.ArgumentList.Add("geometry:margin=1in");
    psi.ArgumentList.Add("-V");
    psi.ArgumentList.Add("papersize=a4");
    psi.ArgumentList.Add("-V");
    psi.ArgumentList.Add("fontsize=11pt");
    psi.ArgumentList.Add("-V");
    psi.ArgumentList.Add("colorlinks=true");
    psi.ArgumentList.Add("-V");
    psi.ArgumentList.Add("linkcolor=blue");
    psi.ArgumentList.Add("-V");
    psi.ArgumentList.Add("urlcolor=blue");

    if (ext == ".md")
    {
        psi.ArgumentList.Add("--number-sections");
        psi.ArgumentList.Add("-V");
        psi.ArgumentList.Add($"title={docTitle}");
    }

    using var process = Process.Start(psi)
        ?? throw new Exception("Failed to start pandoc process.");
    var stderr = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();

    return (process.ExitCode, stderr);
}

record GenerateRequest([property: JsonPropertyName("repoUrl")] string RepoUrl);

record ConvertUrlRequest([property: JsonPropertyName("fileUrl")] string FileUrl);

record GitHubFile(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("download_url")] string? DownloadUrl
);

static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        PropertyNameCaseInsensitive = true
    };
}
