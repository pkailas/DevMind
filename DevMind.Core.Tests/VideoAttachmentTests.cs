// File: VideoAttachmentTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Video clips travel the image road: a DetectedImage whose MimeType starts
// "video/", detected by magic bytes, capped at 64 MB, sent as a video_url part
// only when /props lists "video" under basalt.capabilities. Tests use header
// bytes only — detection never decodes a clip.

using System.Text;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class VideoAttachmentTests : IDisposable
    {
        private static readonly byte[] PngBytes =
            { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };

        // 12-byte ISO-BMFF header: size, "ftyp", brand.
        private static byte[] Ftyp(string brand)
        {
            var bytes = new byte[12];
            bytes[0] = 0; bytes[1] = 0; bytes[2] = 0; bytes[3] = 24;
            Encoding.ASCII.GetBytes("ftyp").CopyTo(bytes, 4);
            Encoding.ASCII.GetBytes(brand).CopyTo(bytes, 8);
            return bytes;
        }

        private static readonly byte[] Mp4Bytes = Ftyp("isom");
        private static readonly byte[] MovBytes = Ftyp("qt  ");
        private static readonly byte[] HeicBytes = Ftyp("heic");
        private static readonly byte[] AvifBytes = Ftyp("avif");
        private static readonly byte[] WebmBytes = { 0x1A, 0x45, 0xDF, 0xA3, 0x42, 0x82, 0x82, 0x01 };
        private static readonly byte[] AviBytes = Encoding.ASCII.GetBytes("RIFF\0\0\0\0AVI ");

        private readonly string _dir;

        public VideoAttachmentTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_video_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
        }

        public void Dispose() => Directory.Delete(_dir, recursive: true);

        private string WriteFile(string name, byte[] content)
        {
            string path = Path.Combine(_dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
            return path;
        }

        // ── V1: detection by content ──────────────────────────────────────────

        [Theory]
        [InlineData("clip.mp4", "isom", "video/mp4")]
        [InlineData("clip.m4v", "isom", "video/mp4")]
        [InlineData("clip.mov", "qt  ", "video/quicktime")]
        public void Sniff_FtypBrand_DecidesMp4VsQuickTime(string name, string brand, string mime)
        {
            string clip = WriteFile(name, Ftyp(brand));
            var hit = Assert.Single(ImagePathScanner.ScanAttachments($"describe {clip}", null).Images);
            Assert.Equal(mime, hit.MimeType);
        }

        [Fact]
        public void Sniff_WebmMagic_IsVideoWebm()
        {
            string clip = WriteFile("clip.webm", WebmBytes);
            Assert.Equal("video/webm",
                Assert.Single(ImagePathScanner.ScanAttachments(clip, null).Images).MimeType);
        }

        [Fact]
        public void Sniff_AviRiffMarker_IsVideoXmsvideo()
        {
            string clip = WriteFile("clip.avi", AviBytes);
            Assert.Equal("video/x-msvideo",
                Assert.Single(ImagePathScanner.ScanAttachments(clip, null).Images).MimeType);
        }

        [Theory]
        [InlineData("photo.heic", "heic")]
        [InlineData("photo.heic", "heix")]
        [InlineData("photo.mif1", "mif1")]
        [InlineData("photo.msf1", "msf1")]
        [InlineData("photo.avif", "avif")]
        [InlineData("photo.avis", "avis")]
        public void Sniff_HeifAndAvifBrands_AreNotVideos(string name, string brand)
        {
            string file = WriteFile(name, Ftyp(brand));
            Assert.Null(ImagePathScanner.SniffMime(Ftyp(brand), 12));
            Assert.Empty(ImagePathScanner.ScanAttachments($"see {file}", null).Images);
        }

        [Fact]
        public void Scan_TextFileRenamedMp4_IsRejected()
        {
            string fake = WriteFile("fake.mp4", Encoding.ASCII.GetBytes("this is not a clip"));
            Assert.Empty(ImagePathScanner.ScanAttachments($"see {fake}", null).Images);
        }

        [Fact]
        public void Scan_QuotedClipWithSpacesAndTrailingPunctuation_Detected()
        {
            string clip = WriteFile("my clip 01.mp4", Mp4Bytes);
            var hit = Assert.Single(ImagePathScanner.ScanAttachments($"check \"{clip}\" please?", null).Images);
            Assert.Equal(clip, hit.FullPath);
            Assert.Equal("video/mp4", hit.MimeType);
        }

        [Fact]
        public void Scan_ClipPlusImagePlusPdf_AllDetectedInAppearanceOrder()
        {
            string png = WriteFile("shot.png", PngBytes);
            string clip = WriteFile("a.mp4", Mp4Bytes);
            string pdf = WriteFile("spec.pdf", Encoding.ASCII.GetBytes("%PDF-1.4\n"));
            var found = ImagePathScanner.ScanAttachments($"compare {png} with {clip} and {pdf}", null);

            Assert.Equal(new[] { png, clip }, found.Images.Select(i => i.FullPath));
            Assert.Equal(new[] { "image/png", "video/mp4" }, found.Images.Select(i => i.MimeType));
            Assert.Single(found.Pdfs);
        }

        [Fact]
        public void Scan_RealMp4NamedPng_AttachesAsVideo()
        {
            // Content wins over the extension, exactly as for images.
            string lying = WriteFile("actually-mp4.png", Mp4Bytes);
            Assert.Equal("video/mp4",
                Assert.Single(ImagePathScanner.ScanAttachments(lying, null).Images).MimeType);
        }

        // ── V2: 64 MB video cap, 10 MB image cap ──────────────────────────────

        [Fact]
        public void TryValidate_ClipOver64Mb_IsTooLargeWithVideoLimit()
        {
            string big = WriteFile("big.mp4", Sized(Mp4Bytes, ImagePathScanner.MaxVideoBytes + 1));

            Assert.False(ImagePathScanner.TryValidate(big, out _, out string error));
            Assert.Contains("too large", error, StringComparison.Ordinal);
            Assert.Contains("64 MB", error, StringComparison.Ordinal);
        }

        [Fact]
        public void TryValidate_20MbClip_IsWithinVideoCap()
        {
            string clip = WriteFile("ok.mp4", Sized(Mp4Bytes, 20 * 1024 * 1024));
            Assert.True(ImagePathScanner.TryValidate(clip, out DetectedImage hit, out _));
            Assert.Equal("video/mp4", hit.MimeType);
        }

        [Fact]
        public void TryValidate_20MbPng_StillHitsTheImageCap()
        {
            string png = WriteFile("big.png", Sized(PngBytes, 20 * 1024 * 1024));
            Assert.False(ImagePathScanner.TryValidate(png, out _, out string error));
            Assert.Contains("10 MB", error, StringComparison.Ordinal);
        }

        private static byte[] Sized(byte[] header, int total)
        {
            var bytes = new byte[total];
            header.CopyTo(bytes, 0);
            return bytes;
        }

        // ── V4: capability from /props ────────────────────────────────────────

        [Fact]
        public void PropsSupportVideo_OnlyWhenListedUnderBasaltCapabilities()
        {
            Assert.True(LlmClient.PropsSupportVideo(JObject.Parse(
                "{\"basalt\":{\"version\":\"0.12.0\",\"capabilities\":[\"answer_now\",\"video\"]}}")));
            Assert.False(LlmClient.PropsSupportVideo(JObject.Parse(
                "{\"basalt\":{\"capabilities\":[\"answer_now\",\"documents\"]}}")));
            Assert.False(LlmClient.PropsSupportVideo(JObject.Parse("{\"model_alias\":\"x\"}")));
            Assert.False(LlmClient.PropsSupportVideo(null!));
        }

        private const string PropsWithVideo =
            "{\"basalt\":{\"version\":\"0.12.0\",\"capabilities\":[\"answer_now\",\"video\"]}," +
            "\"default_generation_settings\":{\"n_ctx\":32768}}";
        private const string PropsWithoutVideo =
            "{\"default_generation_settings\":{\"n_ctx\":32768}}";

        private static LlmClient ConfigureWithProps(FakeSseServer server, string propsBody)
        {
            var client = new LlmClient(new FakeLlmOptions());
            server.GetResponses["/props"] = (200, propsBody);
            client.Configure(server.BaseUrl, apiKey: null);
            return client;
        }

        [Fact]
        public async Task Detection_PropsListingVideo_SupportsVideoTrue()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithVideo);
            await client.WaitForVideoDetectionAsync();
            Assert.True(client.SupportsVideo);
        }

        [Fact]
        public async Task Detection_PropsWithoutVideo_SupportsVideoFalse()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithoutVideo);
            await client.WaitForVideoDetectionAsync();
            Assert.False(client.SupportsVideo);
        }

        [Fact]
        public async Task Send_WaitsForDetection_ThenSendsClip()
        {
            using var server = new FakeSseServer();
            server.BeforeGetResponse = async () => await Task.Delay(300);
            var client = ConfigureWithProps(server, PropsWithVideo);

            // Staged before the /props answer lands: the send must wait, not guess.
            client.StagePendingImage("data:video/mp4;base64,AAAA", @"C:\clips\a.mp4");
            await SendAndAwaitAsync(client, "describe it");

            Assert.Single(MediaParts(server.RequestBodies.Single(), "video_url"));
        }

        [Fact]
        public async Task Send_ServerWithoutVideo_DropsClipKeepsImage()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithoutVideo);
            await client.WaitForVideoDetectionAsync();

            client.StagePendingImage("data:video/mp4;base64,CLIP", @"C:\clips\a.mp4");
            client.StagePendingImage("data:image/png;base64,PIC", @"C:\imgs\001-pic.png");
            await SendAndAwaitAsync(client, "look at both");

            var body = server.RequestBodies.Single();
            Assert.DoesNotContain("video_url", body, StringComparison.Ordinal);
            Assert.Equal(new[] { "data:image/png;base64,PIC" }, MediaParts(body, "image_url"));
            var msg = client.HistorySnapshotForTests().Single(m => m.ContentParts != null);
            Assert.Equal(new[] { @"C:\imgs\001-pic.png" }, msg.ImagePaths!.ToArray());
        }

        // ── V3: part type follows MIME; alignment with an image after a clip ──

        [Fact]
        public async Task Send_ClipThenImage_PartsAndPathsStayAligned()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithVideo);
            await client.WaitForVideoDetectionAsync();

            client.StagePendingImage("data:video/mp4;base64,CLIP", @"C:\clips\a.mp4");
            client.StagePendingImage("data:image/png;base64,PIC", @"C:\imgs\001-pic.png");
            await SendAndAwaitAsync(client, "clip and still");

            var body = server.RequestBodies.Single();
            var parts = LastUserParts(body);
            Assert.Equal(3, parts.Count);
            Assert.Equal("text", (string?)parts[0]["type"]);
            Assert.Equal("video_url", (string?)parts[1]["type"]);
            Assert.Equal("data:video/mp4;base64,CLIP", (string?)parts[1]["video_url"]!["url"]);
            Assert.Equal("image_url", (string?)parts[2]["type"]);
            Assert.Equal("data:image/png;base64,PIC", (string?)parts[2]["image_url"]!["url"]);

            var msg = client.HistorySnapshotForTests().Single(m => m.ContentParts != null);
            Assert.Equal(new[] { @"C:\clips\a.mp4", @"C:\imgs\001-pic.png" }, msg.ImagePaths!.ToArray());
        }

        [Fact]
        public void RebuildContentParts_PreservesVideoUrl()
        {
            var parts = new JArray
            {
                new JObject { ["type"] = "text", ["text"] = "long" },
                new JObject { ["type"] = "video_url", ["video_url"] = new JObject { ["url"] = "data:video/mp4;base64,CLIP" } },
            };
            var rebuilt = LlmClient.RebuildContentParts(parts, "short");
            Assert.Equal(2, rebuilt!.Count);
            Assert.Equal("video_url", (string?)rebuilt[1]["type"]);
            Assert.Equal("data:video/mp4;base64,CLIP", (string?)rebuilt[1]["video_url"]!["url"]);
        }

        // ── V6: flat video token estimate ─────────────────────────────────────

        [Fact]
        public void EstimateMessageTokens_VideoCosts4096_ImageCosts1024()
        {
            var text = new string('x', 400);
            var msg = new ChatMessage("user", text, 1, null, null, new JArray
            {
                new JObject { ["type"] = "text", ["text"] = text },
                new JObject { ["type"] = "video_url", ["video_url"] = new JObject { ["url"] = "data:video/mp4;base64,CLIP" } },
                new JObject { ["type"] = "image_url", ["image_url"] = new JObject { ["url"] = "data:image/png;base64,PIC" } },
            });
            int textTokens = LlmClient.EstimateMessageTokens(new ChatMessage("user", text, 1));
            Assert.Equal(textTokens + LlmClient.VideoTokenEstimatePerPart + LlmClient.ImageTokenEstimatePerPart,
                LlmClient.EstimateMessageTokens(msg));
            Assert.Equal(4096, LlmClient.VideoTokenEstimatePerPart);
        }

        // ── V5: release placeholders name the original path ───────────────────

        [Fact]
        public async Task DropImagesFromHistory_ClipPlaceholderNamesOriginalPath()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithVideo);
            await client.WaitForVideoDetectionAsync();

            client.StagePendingImage("data:video/mp4;base64,CLIP", @"H:\clips\a.mp4");
            client.StagePendingImage("data:image/png;base64,PIC", @"C:\imgs\001-pic.png");
            await SendAndAwaitAsync(client, "watch and look");

            Assert.Equal(2, client.DropImagesFromHistory());
            var msg = client.HistorySnapshotForTests().Single(m => m.Content?.StartsWith("watch and look", StringComparison.Ordinal) == true);
            Assert.Null(msg.ContentParts);
            Assert.Equal(
                "watch and look\n" +
                "[video removed from context - H:\\clips\\a.mp4; call view_image to see it again]\n" +
                "[image removed from context — saved at C:\\imgs\\001-pic.png; call view_image to see it again]",
                msg.Content);
        }

        [Fact]
        public void TransientClip_ReleaseNamesOriginalPath()
        {
            var msg = new ChatMessage("user", "look", 1, null, null, new JArray
            {
                new JObject { ["type"] = "text", ["text"] = "look" },
                new JObject { ["type"] = "video_url", ["video_url"] = new JObject { ["url"] = "data:video/mp4;base64,CLIP" } },
            }, new[] { @"H:\clips\a.mp4" }, new[] { true });

            var released = msg.WithTransientImagesReleased(out int count);
            Assert.Equal(1, count);
            Assert.Equal("look\n[video removed from context - H:\\clips\\a.mp4; call view_image to see it again]",
                released.Content);
        }

        // ── V7: view_image on clips ───────────────────────────────────────────

        private static string WriteClip(string dir, string name, byte[]? header = null)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, header ?? Mp4Bytes);
            return path;
        }

        private static async Task<ExecutionResult> ExecuteAsync(Env env, Func<AgenticExecutor, AgenticExecutor> tweak, params ResponseBlock[] blocks)
        {
            var executor = tweak(new AgenticExecutor(env.Host, new FakeLlmOptions()));
            return await executor.ExecuteAsync(
                new AgenticAction { Type = ActionType.ApplyAndBuild }, new ResponseOutcome(blocks.ToList()));
        }

        private static ResponseBlock ViewBlock(string path, string id)
            => new ResponseBlock { Type = BlockType.ViewImage, FileName = path, ToolCallId = id, FromToolCall = true };

        [Fact]
        public async Task ViewImage_Clip_IsStagedAsVideoWithVideoText()
        {
            using var env = new Env();
            string clip = WriteClip(env.Host.GetWorkingDirectory(), "a.mp4");

            var result = await ExecuteAsync(env, e => e, ViewBlock(clip, "call_1"));

            var staged = Assert.Single(result.StagedImages);
            Assert.Equal(clip, staged.SavedPath);
            Assert.StartsWith("data:video/mp4;base64,", staged.DataUri);
            Assert.Equal("Video a.mp4 (video/mp4, 0 KB) attached to your next request.",
                result.ToolResultsByCallId["call_1"]);
        }

        [Fact]
        public async Task ViewImage_ClipOnServerWithoutVideo_IsAnErrorAndStagesNothing()
        {
            using var env = new Env();
            string clip = WriteClip(env.Host.GetWorkingDirectory(), "a.mp4");

            var result = await ExecuteAsync(env, e => { e.SupportsVideo = () => false; return e; }, ViewBlock(clip, "call_1"));

            Assert.Empty(result.StagedImages);
            string text = result.ToolResultsByCallId["call_1"];
            Assert.StartsWith("[VIEW_IMAGE ERROR]", text, StringComparison.Ordinal);
            Assert.Contains("can't read video", text, StringComparison.Ordinal);
            Assert.Contains("dm-beauty", text, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ViewImage_ThirdClipInOneResponse_IsRefused()
        {
            using var env = new Env();
            var blocks = new List<ResponseBlock>();
            for (int i = 0; i < 3; i++)
                blocks.Add(ViewBlock(WriteClip(env.Host.GetWorkingDirectory(), $"c{i}.mp4"), $"call_{i}"));

            var result = await ExecuteAsync(env, e => e, blocks.ToArray());

            Assert.Equal(2, result.StagedImages.Count);
            Assert.StartsWith("[VIEW_IMAGE ERROR]", result.ToolResultsByCallId["call_2"], StringComparison.Ordinal);
            Assert.Contains("too many clips", result.ToolResultsByCallId["call_2"], StringComparison.Ordinal);
        }

        [Fact]
        public async Task ViewImage_ClipOver64Mb_IsTooLarge()
        {
            using var env = new Env();
            string big = WriteClip(env.Host.GetWorkingDirectory(), "big.mp4", Sized(Mp4Bytes, ImagePathScanner.MaxVideoBytes + 1));

            var result = await ExecuteAsync(env, e => e, ViewBlock(big, "call_1"));

            Assert.Empty(result.StagedImages);
            Assert.Contains("64 MB", result.ToolResultsByCallId["call_1"], StringComparison.Ordinal);
        }

        // ── Retry after 503 keeps the clip (H-87 path re-serializes history) ──

        [Fact]
        public async Task RetryAfter503_ResendsVideoUrl()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithVideo);
            await client.WaitForVideoDetectionAsync();
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));

            client.StagePendingImage("data:video/mp4;base64,CLIP", @"H:\clips\a.mp4");
            await SendAndAwaitAsync(client, "describe it");

            Assert.Equal(2, server.RequestBodies.Count);
            Assert.Single(MediaParts(server.RequestBodies[1], "video_url"));
            Assert.Contains("data:video/mp4;base64,CLIP", server.RequestBodies[1], StringComparison.Ordinal);
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static int CountOccurrences(string text, string needle)
        {
            int count = 0, at = 0;
            while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
            {
                count++;
                at += needle.Length;
            }
            return count;
        }

        private static List<string> MediaParts(string body, string type)
            => ((JArray)JObject.Parse(body)["messages"]!)
                .Select(m => m["content"])
                .OfType<JArray>()
                .SelectMany(parts => parts)
                .Where(p => (string?)p["type"] == type)
                .Select(p => (string)p[type]!["url"]!)
                .ToList();

        private static JArray LastUserParts(string body)
            => ((JArray)JObject.Parse(body)["messages"]!).Last(m => (string?)m["role"] == "user")["content"]!.Value<JArray>()!;

        private static async Task SendAndAwaitAsync(LlmClient client, string message)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.IncrementTurn();
            await client.SendMessageAsync(
                message,
                onToken: _ => { },
                onComplete: () => done.TrySetResult(true),
                onError: ex => done.TrySetException(ex));
            Assert.True(await Task.WhenAny(done.Task, Task.Delay(15000)) == done.Task,
                "SendMessageAsync did not complete within 15s");
            await done.Task;
        }

        // ── Oversize clips are reported; oversize images stay silent ─────────

        [Fact]
        public void Scan_ClipOver64Mb_ReportedAsRejectedVideo()
        {
            string big = WriteFile("big.mp4", Sized(Mp4Bytes, ImagePathScanner.MaxVideoBytes + 1));

            var found = ImagePathScanner.ScanAttachments($"describe {big}", null);

            Assert.Empty(found.Images);
            var rejected = Assert.Single(found.RejectedVideos);
            Assert.Equal(big, rejected.FullPath);
            Assert.Contains("too large", rejected.Reason, StringComparison.Ordinal);
            Assert.Contains("64 MB", rejected.Reason, StringComparison.Ordinal);
        }

        [Fact]
        public void Scan_ImageOver10Mb_StaysSilent()
        {
            string big = WriteFile("big.png", Sized(PngBytes, ImagePathScanner.MaxImageBytes + 1));

            var found = ImagePathScanner.ScanAttachments($"look at {big}", null);

            Assert.Empty(found.Images);
            Assert.Empty(found.RejectedVideos);
        }

        [Fact]
        public void Scan_FakeMp4_IsNeitherAttachedNorRejected()
        {
            string fake = WriteFile("fake.mp4", Encoding.ASCII.GetBytes("not a clip"));

            var found = ImagePathScanner.ScanAttachments(fake, null);

            Assert.Empty(found.Images);
            Assert.Empty(found.RejectedVideos);
        }

        // ── Manual context size still reads video capability from /props ──────

        [Fact]
        public async Task Detection_ManualContextSize_StillReadsVideoFromProps()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithVideo);
            // FakeLlmOptions.ManualContextSize is 32768: the manual branch runs.
            await client.WaitForVideoDetectionAsync();
            Assert.True(client.VideoCapabilityKnown);
            Assert.True(client.SupportsVideo);
            Assert.Contains("/props", server.GetPaths);
        }

        // ── Unknown capability still says the clip was dropped ────────────────

        [Fact]
        public async Task Send_DetectionNeverAnswers_DropsClipAndSaysSo()
        {
            using var server = new FakeSseServer();
            // /props never answers successfully (500 on every probe, startup and
            // lazy alike): the capability stays unknown. The clip must still be
            // dropped AND the drop must be announced — unknown is not silence.
            server.GetResponses["/props"] = (500, "{\"error\":\"boom\"}");
            var client = new LlmClient(new FakeLlmOptions());
            client.Configure(server.BaseUrl, apiKey: null);

            client.StagePendingImage("data:video/mp4;base64,CLIP", @"H:\clips\a.mp4");
            var tokens = new StringBuilder();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.IncrementTurn();
            var send = client.SendMessageAsync(
                "describe it",
                onToken: t => tokens.Append(t),
                onComplete: () => done.TrySetResult(true),
                onError: ex => done.TrySetException(ex));
            Assert.True(await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(30))) == done.Task,
                "send timed out");
            await done.Task;
            await send;

            Assert.False(client.VideoCapabilityKnown);
            Assert.DoesNotContain("video_url", server.RequestBodies.Single(), StringComparison.Ordinal);
            Assert.Contains("not attached", tokens.ToString(), StringComparison.Ordinal);
            Assert.Contains("can't read video", tokens.ToString(), StringComparison.Ordinal);
        }

        // ── Review fixes ──────────────────────────────────────────────────────

        [Theory]
        [InlineData("hevc")]
        [InlineData("hevx")]
        [InlineData("heim")]
        [InlineData("heis")]
        [InlineData("hevm")]
        [InlineData("hevs")]
        [InlineData("M4A ")]
        [InlineData("M4B ")]
        [InlineData("crx ")]
        public void Sniff_HevcAndAudioBrands_AreNotVideos(string brand)
        {
            Assert.Null(ImagePathScanner.SniffMime(Ftyp(brand), 12));
            string file = WriteFile($"x.{brand.Trim()}.mp4", Ftyp(brand));
            Assert.Empty(ImagePathScanner.ScanAttachments(file, null).Images);
        }

        [Fact]
        public void FreeContext_StagedClipCosts4096_StagedImageCosts1024()
        {
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithVideo);
            const string text = "look";
            int baseline = client.EstimateFreeContextTokens(text, 0)!.Value;

            client.StagePendingImage("data:video/mp4;base64,CLIP", @"H:\clips\a.mp4");
            Assert.Equal(baseline - LlmClient.VideoTokenEstimatePerPart,
                client.EstimateFreeContextTokens(text, 0)!.Value);

            client.StagePendingImage("data:image/png;base64,PIC", @"C:\imgs\001-pic.png");
            Assert.Equal(baseline - LlmClient.VideoTokenEstimatePerPart - LlmClient.ImageTokenEstimatePerPart,
                client.EstimateFreeContextTokens(text, 0)!.Value);
        }

        [Fact]
        public async Task Send_DroppedClip_AnnouncedAtDrainEvenWhenCapabilityWasKnown()
        {
            // The drain is the only place a clip drops, so the announcement
            // lives there: exactly one line, not a pre-drain and a drain one.
            using var server = new FakeSseServer();
            var client = ConfigureWithProps(server, PropsWithoutVideo);
            await client.WaitForVideoDetectionAsync();
            Assert.True(client.VideoCapabilityKnown);

            client.StagePendingImage("data:video/mp4;base64,CLIP", @"H:\clips\a.mp4");
            var tokens = new StringBuilder();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.IncrementTurn();
            var send = client.SendMessageAsync(
                "describe it",
                onToken: t => tokens.Append(t),
                onComplete: () => done.TrySetResult(true),
                onError: ex => done.TrySetException(ex));
            await done.Task;
            await send;

            Assert.DoesNotContain("video_url", server.RequestBodies.Single(), StringComparison.Ordinal);
            string text = tokens.ToString();
            Assert.Contains("not attached", text, StringComparison.Ordinal);
            Assert.Contains("can't read video", text, StringComparison.Ordinal);
            // The line itself says "not attached" twice ("[not attached:" and
            // "clips not attached"), so count the bracketed prefix.
            Assert.True(CountOccurrences(text, "[not attached:") == 1,
                "token stream was: " + text.Replace("\n", "\\n"));
        }

        /// <summary>DEVMIND_SERVER_TYPE=llama + manual size: the startup probe is
        /// skipped, so the first clip decision must fetch /props on demand.</summary>
        [Fact]
        public async Task OnDemandProbe_ForcedServerTypeManualSize_ReadsVideoFromProps()
        {
            using var server = new FakeSseServer();
            server.GetResponses["/props"] = (200, PropsWithVideo);
            var client = new LlmClient(new FakeLlmOptions());
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

            Assert.False(client.VideoCapabilityKnown);
            await client.WaitForVideoDetectionAsync();
            Assert.True(client.VideoCapabilityKnown);
            Assert.True(client.SupportsVideo);
            Assert.Equal(1, server.GetPaths.Count(p => p == "/props"));
        }

        [Fact]
        public async Task Probe_404_SettlesAsNoVideo_AndIsNotReasked()
        {
            using var server = new FakeSseServer();
            server.GetResponses["/props"] = (404, "");
            var client = new LlmClient(new FakeLlmOptions());
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

            await client.WaitForVideoDetectionAsync();
            await client.WaitForVideoDetectionAsync();

            Assert.True(client.VideoCapabilityKnown);
            Assert.False(client.SupportsVideo);
            Assert.Equal(1, server.GetPaths.Count(p => p == "/props"));
        }

        [Fact]
        public async Task Probe_500_CountsAsNoVideo_ButTheNextClipAsksAgain_AndConfigureResets()
        {
            using var server = new FakeSseServer();
            server.GetResponses["/props"] = (500, "{\"error\":\"boom\"}");
            var client = new LlmClient(new FakeLlmOptions());
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

            await client.WaitForVideoDetectionAsync();
            Assert.False(client.VideoCapabilityKnown);
            Assert.False(client.SupportsVideo);   // unknown after a failed probe = no video
            Assert.Equal(1, server.GetPaths.Count(p => p == "/props"));

            // The server was only restarting: the next clip gets through.
            server.GetResponses["/props"] = (200, PropsWithVideo);
            await client.WaitForVideoDetectionAsync();
            Assert.True(client.SupportsVideo);

            // A new endpoint starts from "unknown", not from the old answer.
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }
            Assert.False(client.VideoCapabilityKnown);
            Assert.False(client.SupportsVideo);
        }

        [Fact]
        public async Task NoClips_NoPropsRequest()
        {
            using var server = new FakeSseServer();
            var client = new LlmClient(new FakeLlmOptions());
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

            await SendAndAwaitAsync(client, "plain text, no media");

            Assert.Equal(0, server.GetPaths.Count(p => p == "/props"));
            Assert.Single(server.RequestBodies);
        }

        [Fact]
        public async Task LoopDriver_ClipViewImage_WaitsAndRefusesOnServerWithoutVideo()
        {
            using var server = new FakeSseServer();
            server.GetResponses["/props"] = (200, PropsWithoutVideo);
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_loopvideo_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string clip = WriteClip(dir, "a.mp4");
                var client = new LlmClient(new FakeLlmOptions());
                string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
                try { client.Configure(server.BaseUrl, apiKey: null!); }
                finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

                server.SseQueue.Add(FakeSseServer.BuildToolCallSse(
                    "view_image", "{\"path\":\"" + clip.Replace("\\", "\\\\") + "\"}"));
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.IncrementTurn();
                var send = client.SendMessageAsync("look at the clip",
                    onToken: _ => { },
                    onComplete: () => done.TrySetResult(true),
                    onError: ex => done.TrySetException(ex));
                Assert.True(await Task.WhenAny(done.Task, Task.Delay(15000)) == done.Task, "send timed out");
                await done.Task;
                await send;
                Assert.NotNull(client.LastToolCalls);

                var driver = new LoopDriver(client, new FakeHost(dir), new NoopCallbacks(),
                    new FakeLlmOptions(), new LoopState());
                var turn = await driver.ProcessIterationAsync("look at the clip", "", "dotnet build",
                    CancellationToken.None);

                Assert.Equal(LoopIterationKind.ShouldReTrigger, turn.Kind);
                Assert.True(client.VideoCapabilityKnown);
                Assert.False(client.SupportsVideo);
                Assert.Equal(1, server.GetPaths.Count(p => p == "/props")); // probed once, lazily
                Assert.Contains(client.HistorySnapshotForTests(),
                    m => m.Role == "tool" && m.Content.Contains("can't read video", StringComparison.Ordinal));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public async Task LoopDriver_ImageViewImage_NeverWaitsForVideoDetection()
        {
            using var server = new FakeSseServer();
            // /props hangs: an image-only iteration must not pay the 5 s wait.
            server.BeforeGetResponse = async () => await Task.Delay(TimeSpan.FromSeconds(30));
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_loopimage_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string png = Path.Combine(dir, "shot.png");
                File.WriteAllBytes(png, PngBytes);
                var client = new LlmClient(new FakeLlmOptions());
                string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
                try { client.Configure(server.BaseUrl, apiKey: null!); }
                finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

                server.SseQueue.Add(FakeSseServer.BuildToolCallSse(
                    "view_image", "{\"path\":\"" + png.Replace("\\", "\\\\") + "\"}"));
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.IncrementTurn();
                var send = client.SendMessageAsync("look at the image",
                    onToken: _ => { },
                    onComplete: () => done.TrySetResult(true),
                    onError: ex => done.TrySetException(ex));
                Assert.True(await Task.WhenAny(done.Task, Task.Delay(15000)) == done.Task, "send timed out");
                await done.Task;
                await send;

                var driver = new LoopDriver(client, new FakeHost(dir), new NoopCallbacks(),
                    new FakeLlmOptions(), new LoopState());
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var turn = await driver.ProcessIterationAsync("look at the image", "", "dotnet build",
                    CancellationToken.None);
                sw.Stop();

                Assert.Equal(LoopIterationKind.ShouldReTrigger, turn.Kind);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4),
                    $"image iteration waited {sw.Elapsed} — the gate should skip it");
                Assert.Equal(0, server.GetPaths.Count(p => p == "/props"));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }
    }
}
