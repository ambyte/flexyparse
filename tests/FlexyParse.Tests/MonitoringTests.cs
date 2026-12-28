using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FlexyParse.Hosting;
using FlexyParse.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace FlexyParse.Tests;

public sealed partial class HttpConversionTests
{
    private static AuthenticationHeaderValue MonitorLogin(string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("monitor:" + password)));

    [Theory]
    [InlineData("/monitor")]
    [InlineData("/monitor/status")]
    public async Task MonitorRequiresSeparatePassword(string path)
    {
        await using var disabled = await TestServer.StartAsync();
        using var missing = await disabled.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var password = Guid.NewGuid().ToString();
        await using var server = await TestServer.StartAsync(apiKey: TestApiKey, monitorPassword: password);
        var client = server.Client;
        using var challenge = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
        Assert.Equal("Basic", Assert.Single(challenge.Headers.WwwAuthenticate).Scheme);
        client.DefaultRequestHeaders.Authorization = MonitorLogin(TestApiKey);
        using var denied = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = MonitorLogin(password);
        using var granted = await client.GetAsync(path);
        granted.EnsureSuccessStatusCode();
        Assert.True(granted.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task MonitorCountsFilesOnceAcrossFormatsAndSources()
    {
        var password = Guid.NewGuid().ToString();
        await using var server = await TestServer.StartAsync(monitorPassword: password);
        var client = server.Client;
        client.DefaultRequestHeaders.Authorization = MonitorLogin(password);
        using var form = Form("# A", "same.md");
        form.Add(new StringContent("# B"), "files", "same.md");
        form.Add(new StringContent("md"), "to_formats");
        form.Add(new StringContent("html"), "to_formats");
        using var success = await client.PostAsync("/v1/convert/file", form);
        success.EnsureSuccessStatusCode();
        using var bad = Form("invalid", "broken.pdf");
        using var failed = await client.PostAsync("/v1/convert/file", bad);
        Assert.False(failed.IsSuccessStatusCode);
        using var submitted = await client.PostAsJsonAsync("/v1/convert/source/async", new
        {
            file_sources = new[] { Base64Source("# C", "other.md") }
        });
        var task = await submitted.Content.ReadFromJsonAsync<ConversionTaskStatus>();
        await WaitForTaskAsync(client, task!.TaskId, "success");
        var snapshot = await client.GetFromJsonAsync<ProcessingMonitor.Snapshot>("/monitor/status");
        Assert.Equal(3, snapshot!.ProcessedDocuments);
        Assert.Equal(1, snapshot.FailedDocuments);
        Assert.Empty(snapshot.Documents);
        Assert.Equal(0, snapshot.PendingSources);
    }

    [Fact]
    public async Task MonitorShowsRunningAndQueuedDocuments()
    {
        var password = Guid.NewGuid().ToString();
        var converter = new TaskGateConverter();
        await using var server = await TestServer.StartAsync(services =>
        {
            services.AddSingleton<IDocumentConverter>(converter);
            services.Configure<AsyncConversionOptions>(options => options.WorkerCount = 1);
        }, monitorPassword: password);
        var client = server.Client;
        client.DefaultRequestHeaders.Authorization = MonitorLogin(password);
        await SubmitTaskAsync(client);
        await converter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await SubmitTaskAsync(client);
        var snapshot = await client.GetFromJsonAsync<ProcessingMonitor.Snapshot>("/monitor/status");
        converter.Release.TrySetResult();
        Assert.Equal(["processing", "queued"], snapshot!.Documents.Select(item => item.Status).Order());
        await WaitForTaskAsync(client, second, "success");
    }
}
