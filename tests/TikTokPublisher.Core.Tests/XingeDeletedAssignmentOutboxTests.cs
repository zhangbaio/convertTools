using System.Net;
using System.Text.Json;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class XingeDeletedAssignmentOutboxTests
{
    [Fact]
    public async Task PendingDeletionRetriesAfterRestartOnlyForItsOriginalConnection()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var prepared = new XingeDeletedAssignment(19, "account", "scope", "series", "workspace", "project");
            var first = new XingeDeletedAssignmentOutbox(dir.FullName, "/assignments");
            first.Prepare(prepared);
            var calls = 0;
            using var client = new HttpClient(new StubHandler(async request =>
            {
                calls++;
                Assert.Equal("https://xinge.test/assignments/19/release-deleted", request.RequestUri?.AbsoluteUri);
                Assert.Equal("original", request.Headers.GetValues("X-Remote-Client-ID").Single());
                using var requestBody = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("account", requestBody.RootElement.GetProperty("account_profile_id").GetString());
                Assert.Equal("series", requestBody.RootElement.GetProperty("series_identity").GetString());
                return calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"result":"released"}""") };
            }));
            var original = new XingeConnectionCredentials("https://xinge.test", "original", "test-token", "scope");
            var other = new XingeConnectionCredentials("https://other.test", "other", "test-token", "other");
            var restarted = new XingeDeletedAssignmentOutbox(dir.FullName, "/assignments");
            await restarted.FlushAsync(client, other, (_, _) => Task.FromResult(true), null, CancellationToken.None);
            await restarted.FlushAsync(client, original, (_, _) => Task.FromResult(false), null, CancellationToken.None);
            Assert.Equal(0, calls);

            await restarted.FlushAsync(client, original, (_, _) => Task.FromResult(true), null, CancellationToken.None);
            Assert.True(restarted.Contains("scope", 19));
            var afterNetwork = new XingeDeletedAssignmentOutbox(dir.FullName, "/assignments");
            await afterNetwork.FlushAsync(client, original, (_, _) => Task.FromResult(false), null, CancellationToken.None);
            Assert.Equal(2, calls);
            Assert.False(afterNetwork.Contains("scope", 19));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
