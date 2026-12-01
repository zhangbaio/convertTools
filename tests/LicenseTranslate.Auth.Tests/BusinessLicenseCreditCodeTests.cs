using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LicenseTranslate.Core;
using SkiaSharp;
using Xunit;

namespace LicenseTranslate.Auth.Tests;

public class BusinessLicenseCreditCodeTests
{
    private const string Valid = "91350100M000100Y43";

    [Theory]
    [InlineData(Valid, Valid, false)]
    [InlineData("91350100M000100Y48", Valid, true)]
    [InlineData("91350100M000100Y48", "91350100M000100Y48", true)]
    [InlineData("91350100M000100Y433", "91350100M000100Y433", true)]
    [InlineData("91350100O000100Y43", "91350100O000100Y43", true)]
    public async Task ReadsRealJpegAndRequiresAgreeingValidatedCrop(string full, string detail, bool pending)
    {
        var path = Path.Combine(Path.GetTempPath(), $"license-fixture-{Guid.NewGuid():N}.jpeg");
        try
        {
            using var image = new SKBitmap(200, 300);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 95);
            await File.WriteAllBytesAsync(path, encoded.ToArray());
            using var handler = new ModelFixture(full, detail);
            var draft = await BusinessLicenseVision.ReadAsync(path, new BusinessLicenseTranslationOptions
            {
                ApiKey = "fixture",
                Model = "fixture",
                BaseUrl = "https://model.example.test",
                Handler = handler
            });
            Assert.Equal(2, handler.Calls);
            var review = Assert.IsType<BusinessLicenseCreditReview>(draft.CreditReview);
            Assert.Equal(pending, review.Pending);
            Assert.Equal(full, review.Full);
            Assert.Equal(detail, review.Detail);
            Assert.Equal(pending ? "" : Valid, draft.CreditCode);
            if (pending)
                Assert.Throws<InvalidOperationException>(() => BusinessLicenseCreditCode.EnsureExportable(draft));
            draft.CreditCode = Valid;
            draft.CreditCodeEdited = true;
            draft.ApplyRecognizedCredit(new BusinessLicenseDraft { CreditReview = new(full, "", null) });
            Assert.Equal(Valid, draft.CreditCode);
            BusinessLicenseCreditCode.EnsureExportable(draft);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class ModelFixture(string full, string detail) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var image = body.RootElement.GetProperty("messages")[1].GetProperty("content")[1].GetProperty("image_url")
                .GetProperty("url").GetString()!;
            var format = Calls == 0 ? "jpeg" : "png";
            Assert.StartsWith($"data:image/{format};base64,", image);
            var data = Convert.FromBase64String(image[(image.IndexOf(',') + 1)..]);
            using var imageData = SKData.CreateCopy(data);
            using var codec = SKCodec.Create(imageData);
            Assert.Equal(format, codec.EncodedFormat.ToString(), ignoreCase: true);
            var info = codec.Info;
            Assert.Equal(Calls == 0 ? 200 : 150, info.Width);
            Assert.Equal(Calls == 0 ? 300 : 40, info.Height);
            var reply = Calls++ == 0
                ? JsonSerializer.Serialize(new { creditCode = full, creditBounds = new[] { 100, 200, 300, 700 }, creditRotation = 90, name = "示例公司" })
                : JsonSerializer.Serialize(new { creditCode = detail });
            var json = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = reply } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
