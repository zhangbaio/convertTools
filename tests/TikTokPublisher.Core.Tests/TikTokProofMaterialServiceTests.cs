using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace TikTokPublisher.Core.Tests;

public sealed class TikTokProofMaterialServiceTests
{
    private const int HalfTurnDrawingAngle = 180 * 60_000;

    [Fact]
    public void Mac_wps_discovers_local_installation_when_settings_came_from_windows()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new ProofTemplateFixture();
        var bin = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "WPS.app", "Contents", "MacOS"));
        var cli = Path.Combine(bin.FullName, "wpscli");
        File.WriteAllText(cli, "");
        MacWpsPdfExport.ResolveCli(@"C:\Program Files\Kingsoft\wps.exe", null, [fixture.DirectoryPath])
            .Should().Be(cli);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mac_wps_uses_only_local_cli_or_preserves_existing_pdf(bool cliInstalled)
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new ProofTemplateFixture();
        var bundle = Path.Combine(fixture.DirectoryPath, "WPS 测试.app");
        var bin = Directory.CreateDirectory(Path.Combine(bundle, "Contents", "MacOS")).FullName;
        var source = fixture.CreateTemplate();
        var output = Path.Combine(fixture.DirectoryPath, "out.pdf");
        File.WriteAllText(output, "original");
        if (cliInstalled)
        {
            var cli = Path.Combine(bin, "wpscli");
            File.WriteAllText(cli, """
                #!/bin/sh
                test "$#" -eq 4 && test "$1" = word2pdf && test -f "$2" && test "$3" = --output || exit 2
                printf '%%PDF-1.7\nfixture\n' > "$4"
                """);
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var service = new TikTokProofMaterialPdfRenderService();
        var render = () => service.RenderAsync(source, output, new() { WpsExecutablePath = bundle });
        if (cliInstalled)
        {
            (await render()).RendererName.Should().Be("WPS");
            File.ReadAllText(output).Should().StartWith("%PDF-");
        }
        else
        {
            await render.Should().ThrowAsync<InvalidOperationException>().WithMessage("*wpscli*");
            File.ReadAllText(output).Should().Be("original");
        }
    }

    private static readonly byte[] TemplateSealBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static readonly byte[] ReplacementSealBytes = CreateTransparentSealBytes();

    [Fact]
    public void Request_defaults_to_wps_and_180_second_timeout()
    {
        var request = CreateRequest("template.docx", "证明材料.pdf");

        request.PreferredPdfRenderer.Should().Be(TikTokProofMaterialPdfRendererPreference.Wps);
        request.RenderTimeout.Should().Be(TimeSpan.FromSeconds(180));
    }

    [Fact]
    public void Queue_request_prefers_wps_when_loading_legacy_libreoffice_settings()
    {
        using var fixture = new ProofTemplateFixture();
        var wpsPath = Path.Combine(fixture.DirectoryPath, "wps.exe");
        var legacy = new JsonObject
        {
            ["tiktok_proof_pdf_renderer"] = "libreoffice",
            ["tiktok_proof_template_docx_path"] = fixture.CreateTemplate(),
            ["tiktok_proof_wps_path"] = wpsPath,
            ["tiktok_proof_keep_docx"] = true,
        };
        var settings = ClientSettingsPolicy.Decode(legacy);
        var request = TikTokProofMaterialService.CreateQueueRequest(
            new QueueProjectItem { NewTitle = "测试剧名" }, settings, new TikTokAccountProfile(), fixture.DirectoryPath);

        request.PreferredPdfRenderer.Should().Be(TikTokProofMaterialPdfRendererPreference.Wps);
        request.WpsExecutablePath.Should().Be(wpsPath);
        request.KeepIntermediateDocx.Should().BeTrue();

        ClientSettingsPolicy.Merge(legacy, settings);
        legacy.ContainsKey("tiktok_proof_pdf_renderer").Should().BeFalse();
    }

    [Fact]
    public void Built_in_agreement_mode_and_language_survive_settings_roundtrip()
    {
        var payload = new JsonObject
        {
            ["tiktok_proof_agreement_renderer"] = "builtin",
            ["tiktok_proof_template_language"] = "en",
        };
        var settings = ClientSettingsPolicy.Decode(payload);
        ClientSettingsPolicy.Merge(payload, settings.Clone());
        var reloaded = ClientSettingsPolicy.Decode(payload);
        reloaded.TiktokProofAgreementRenderer.Should().Be("builtin");
        reloaded.TiktokProofTemplateLanguage.Should().Be("en");
    }

    [Theory]
    [InlineData("zh", "权利声明", false)]
    [InlineData("en", "RIGHTS DECLARATION", true)]
    public async Task Built_in_pdf_uses_program_templates_and_never_calls_office(
        string language, string title, bool keepDocx)
    {
        using var fixture = new ProofTemplateFixture();
        var template = TikTokProofMaterialTemplateProvider.EnsureBuiltInTemplate(fixture.DirectoryPath, language);
        var output = Path.Combine(fixture.DirectoryPath, TikTokProofMaterialService.ProofPdfFileName);
        var seal = Path.Combine(fixture.DirectoryPath, "seal.png");
        await File.WriteAllBytesAsync(seal, ReplacementSealBytes);
        var request = new TikTokProofMaterialRequest(template, output,
            "版权公司 Rights Holder", "声明人公司 Declarant", "需要换行的剧名 " + new string('特', 70), new DateOnly(2026, 12, 2))
        {
            PreferredPdfRenderer = TikTokProofMaterialPdfRendererPreference.BuiltIn,
            KeepIntermediateDocx = keepDocx,
            SealImagePath = seal,
        };
        var officeCalls = 0;
        var externalRenderer = new StubRenderer("外部组件", (_, _, _) =>
        {
            officeCalls++;
            throw new InvalidOperationException("Office 不可用");
        });
        var service = new TikTokProofMaterialService(pdfRenderService:
            new TikTokProofMaterialPdfRenderService(externalRenderer, externalRenderer));

        var result = await service.GenerateAsync(request);

        officeCalls.Should().Be(0);
        result.PdfRenderer.Should().Be("内置 PDF");
        result.Replacements.SealImages.Should().Be(1);
        File.Exists(Path.Combine(fixture.DirectoryPath, TikTokProofMaterialService.ProofDocxFileName)).Should().Be(keepDocx);
        TikTokProofMaterialPdfRenderService.ValidatePdf(output);
        using var parsed = PdfSharp.Pdf.IO.PdfReader.Open(output, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        parsed.PageCount.Should().BeGreaterThan(0);
        parsed.Info.Title.Should().Be(title);
        TikTokProofMaterialService.ComputeFingerprint(request).Should().NotBe(
            TikTokProofMaterialService.ComputeFingerprint(request with { PreferredPdfRenderer = TikTokProofMaterialPdfRendererPreference.Wps }));
    }

    [Fact]
    public void Proof_checkpoint_falls_back_to_workflow_sidecar_when_legacy_database_cannot_migrate()
    {
        var workspace = Path.Combine(Path.GetTempPath(), $"proof-sidecar-{Guid.NewGuid():N}");
        var source = Path.Combine(workspace, "source-project");
        var workflow = Path.Combine(workspace, "workflow", "source-project");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(workflow);
        var databasePath = WorkspaceQueuePaths.QueueDatabasePath(workspace);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE project_state_documents (
                    document_id TEXT NOT NULL,
                    project_id TEXT NOT NULL DEFAULT '',
                    workspace_path TEXT NOT NULL DEFAULT '',
                    project_dir TEXT NOT NULL DEFAULT '',
                    workflow_project_dir TEXT NOT NULL DEFAULT '',
                    document_type TEXT NOT NULL DEFAULT '',
                    payload_json TEXT NOT NULL DEFAULT '{}',
                    created_at TEXT NOT NULL DEFAULT '',
                    updated_at TEXT NOT NULL DEFAULT ''
                );
                INSERT INTO project_state_documents (document_id) VALUES ('duplicate'), ('duplicate');
                """;
            command.ExecuteNonQuery();
        }
        var context = new ProjectWorkspaceContext(source, workflow, workspace);
        var request = CreateRequest(
            Path.Combine(workflow, "template.docx"),
            Path.Combine(workflow, TikTokProofMaterialService.ProofPdfFileName));
        var result = new TikTokProofMaterialResult(
            request.OutputPdfPath,
            null,
            "WPS",
            new TikTokProofMaterialReplacementCounts(1, 1, 1, 1, 0));

        try
        {
            var logs = new List<string>();
            TikTokProofMaterialService.SaveState(
                context,
                request,
                "sidecar-fingerprint",
                result,
                coreCompleted: true,
                sourceFileScreenshotsCompleted: true,
                aiGenerationScreenshotsCompleted: true,
                editingProjectFilesCompleted: true,
                logs.Add);

            var sidecar = Path.Combine(workflow, TikTokProofMaterialService.StateSidecarFileName);
            File.Exists(sidecar).Should().BeTrue();
            using (var document = JsonDocument.Parse(File.ReadAllText(sidecar)))
            {
                document.RootElement.GetProperty("fingerprint").GetString().Should().Be("sidecar-fingerprint");
                document.RootElement.GetProperty("core_fingerprint").GetString().Should().Be("sidecar-fingerprint");
                document.RootElement.GetProperty("source_info_fingerprint").GetString().Should().Be("sidecar-fingerprint");
                document.RootElement.GetProperty("ai_screenshot_fingerprint").GetString().Should().Be("sidecar-fingerprint");
                document.RootElement.GetProperty("editing_project_fingerprint").GetString().Should().Be("sidecar-fingerprint");
            }

            TikTokProofMaterialService.LoadState(context)["fingerprint"].GetString()
                .Should().Be("sidecar-fingerprint");
            logs.Should().ContainSingle(message =>
                message.Contains("已使用本地侧车断点继续", StringComparison.Ordinal));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task Publish_item_prerequisite_skips_generation_when_only_manual_materials_are_selected()
    {
        var account = new TikTokAccountProfile
        {
            TiktokCopyrightMaterialTypes =
            [
                "work_registration_certificate",
                "opening_ending_rights_notice",
            ],
        };

        var result = await TikTokProofMaterialService.EnsureCurrentForUploadAsync(
            new PublishItem(), account, log: null, CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Publish_item_prerequisite_requires_the_project_directory_for_timestamp()
    {
        var account = new TikTokAccountProfile
        {
            TiktokCopyrightMaterialTypes = ["filing_or_distribution_license", "opening_ending_rights_notice"],
        };
        var action = () => TikTokProofMaterialService.EnsureCurrentForUploadAsync(
            new PublishItem(), account, log: null, CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*未提供当前项目目录*可信时间戳 PDF*");
    }

    [Fact]
    public async Task Publish_item_prerequisite_requires_current_project_directory_for_cooperation_agreement()
    {
        Func<Task<string>> action = () => TikTokProofMaterialService.EnsureCurrentForUploadAsync(
            new PublishItem(), new TikTokAccountProfile(), log: null, CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*未提供当前项目目录*workflow/证明材料.pdf*");
    }

    [Fact]
    public void Source_information_rejects_a_configuration_that_cannot_supply_four_files()
    {
        var workspace = Path.Combine(Path.GetTempPath(), $"proof-source-preflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);

        try
        {
            var selection = TikTokSourceFileInfoPackageSelection.FromEnabledSteps(
                [QueueStepRegistry.GenerateProofMaterial],
                includeRoleVector: false,
                includeRoleSceneScreenshot: false);
            var action = () => TikTokSourceFileInfoUploadPackageService.ValidateExistingPrerequisites(
                workspace,
                selection);

            action.Should().Throw<InvalidOperationException>()
                .WithMessage("*至少需要 4 个文件*");
        }
        finally
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void Source_information_does_not_require_unchecked_role_step()
    {
        var workspace = Path.Combine(Path.GetTempPath(), $"proof-role-preflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);

        try
        {
            File.WriteAllBytes(
                Path.Combine(workspace, TikTokAiScriptOutlineService.OutputFileName),
                "%PDF-1.7\noutline"u8.ToArray());
            File.WriteAllBytes(
                Path.Combine(workspace, "测试剧前5集剧本.pdf"),
                "%PDF-1.7\nscript"u8.ToArray());
            var selection = TikTokSourceFileInfoPackageSelection.FromEnabledSteps(
                [QueueStepRegistry.GenerateAiScriptOutline,
                 QueueStepRegistry.GenerateEpisodeScript,
                 QueueStepRegistry.GenerateProofMaterial],
                includeRoleVector: false,
                includeRoleSceneScreenshot: false);
            var prerequisites = TikTokSourceFileInfoUploadPackageService.ValidateExistingPrerequisites(
                workspace,
                selection);

            prerequisites.RoleVectorImage.Should().BeNull();
            selection.IncludeRoleSceneScreenshot.Should().BeTrue();
            Directory.Exists(TikTokReferenceSourcePackageService.GetRoot(workspace))
                .Should().BeFalse("未启用角色矢量图步骤时不得隐式创建角色参考包");
        }
        finally
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void Builder_replaces_split_text_and_preserves_floating_seal_and_formatting()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var sourceHash = File.ReadAllBytes(templatePath);
        var sourceSnapshot = ReadDocumentSnapshot(templatePath);
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            CopyrightCompanyName = "北京版权科技有限公司",
            DramaTitle = "替换后的新剧名",
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            result.Replacements.Should().Be(
                new TikTokProofMaterialReplacementCounts(1, 2, 1, 1, 0));
            File.ReadAllBytes(templatePath).Should().Equal(sourceHash);

            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            outputSnapshot.Text.Should().Contain("致【北京版权科技有限公司】");
            outputSnapshot.Text.Should().Contain("剧名暂定【替换后的新剧名】");
            outputSnapshot.Text.Should().Contain("2026年【7】月【14】日");
            outputSnapshot.Text.Should().NotContain(TikTokProofMaterialDocumentBuilder.TemplateCopyrightCompanyName);
            outputSnapshot.Text.Should().NotContain(TikTokProofMaterialDocumentBuilder.TemplateDramaTitle);
            outputSnapshot.AnchorXml.Should().Be(sourceSnapshot.AnchorXml);
            outputSnapshot.ImageBytes.Should().Equal(sourceSnapshot.ImageBytes);
            outputSnapshot.BoldCount.Should().Be(sourceSnapshot.BoldCount);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public void Builder_reports_locked_template_in_chinese()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var request = CreateRequest(
            templatePath,
            Path.Combine(fixture.DirectoryPath, "证明材料.pdf"));
        using var lockedTemplate = new FileStream(
            templatePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.None);

        var action = () => new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);

        action.Should().Throw<IOException>()
            .WithMessage("*证明材料 Word 模板正在被其他程序占用*")
            .WithMessage("*请关闭 WPS、Word*");
    }

    [Fact]
    public void Builder_replaces_seal_bytes_without_rebuilding_floating_anchor()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var sealPath = Path.Combine(fixture.DirectoryPath, "new-seal.png");
        var transparentSealBytes = CreateTransparentSealBytes();
        File.WriteAllBytes(sealPath, transparentSealBytes);
        var sourceSnapshot = ReadDocumentSnapshot(templatePath);
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            DeclarantCompanyName = "上海新主体科技有限公司",
            SealImagePath = sealPath,
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            result.Replacements.SealImages.Should().Be(1);
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            outputSnapshot.AnchorXml.Should().Be(sourceSnapshot.AnchorXml);
            outputSnapshot.ImageBytes.Should().Equal(transparentSealBytes);
            outputSnapshot.Text.Split("上海新主体科技有限公司").Length.Should().Be(3);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public void Builder_clears_legacy_template_rotation_when_replacing_seal()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate(sealRotation: HalfTurnDrawingAngle);
        var sealPath = Path.Combine(fixture.DirectoryPath, "upright-seal.png");
        var sealBytes = CreateTransparentSealBytes();
        File.WriteAllBytes(sealPath, sealBytes);
        var sourceSnapshot = ReadDocumentSnapshot(templatePath);
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            DeclarantCompanyName = "正向印章公司",
            SealImagePath = sealPath,
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            sourceSnapshot.SealRotation.Should().Be(HalfTurnDrawingAngle);
            outputSnapshot.SealRotation.Should().BeNull();
            outputSnapshot.AnchorXmlWithoutRotation.Should().Be(sourceSnapshot.AnchorXmlWithoutRotation);
            outputSnapshot.ImageBytes.Should().Equal(sealBytes);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public void Builder_clears_legacy_rotation_when_using_the_template_seal()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate(sealRotation: HalfTurnDrawingAngle);
        var sourceSnapshot = ReadDocumentSnapshot(templatePath);
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            result.Replacements.SealImages.Should().Be(0);
            sourceSnapshot.SealRotation.Should().Be(HalfTurnDrawingAngle);
            outputSnapshot.SealRotation.Should().BeNull();
            outputSnapshot.AnchorXmlWithoutRotation.Should().Be(sourceSnapshot.AnchorXmlWithoutRotation);
            outputSnapshot.ImageBytes.Should().Equal(sourceSnapshot.ImageBytes);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public void Builder_normalizes_the_real_built_in_template_and_preserves_its_crop()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = TikTokProofMaterialTemplateProvider.EnsureBuiltInTemplate(fixture.DirectoryPath);
        var sourceSnapshot = ReadDocumentSnapshot(templatePath);
        var request = new TikTokProofMaterialRequest(
            templatePath,
            Path.Combine(fixture.DirectoryPath, "证明材料.pdf"),
            TikTokProofMaterialDocumentBuilder.TemplateCopyrightCompanyName,
            TikTokProofMaterialDocumentBuilder.TemplateDeclarantCompanyName,
            "新剧名",
            new DateOnly(2026, 7, 14))
        {
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            outputSnapshot.SealRotation.Should().BeNull();
            outputSnapshot.AnchorXmlWithoutRotation.Should().Be(sourceSnapshot.AnchorXmlWithoutRotation);
            outputSnapshot.ImageBytes.Should().Equal(sourceSnapshot.ImageBytes);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    public void Builder_makes_opaque_raster_seal_background_transparent(string extension)
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var sealPath = Path.Combine(fixture.DirectoryPath, $"opaque-seal{extension}");
        using (var seal = new Image<Rgba32>(64, 64, Color.White))
        {
            seal.ProcessPixelRows(accessor =>
            {
                for (var y = 18; y < 46; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (var x = 18; x < 46; x++)
                    {
                        row[x] = new Rgba32(220, 20, 30, 255);
                    }
                }

                accessor.GetRowSpan(32)[17] = new Rgba32(255, 210, 210, 255);
            });
            if (string.Equals(extension, ".jpg", StringComparison.Ordinal))
            {
                seal.SaveAsJpeg(sealPath);
            }
            else
            {
                seal.SaveAsPng(sealPath);
            }
        }

        var sourceSnapshot = ReadDocumentSnapshot(templatePath);
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            DeclarantCompanyName = "自动透明印章公司",
            SealImagePath = sealPath,
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            outputSnapshot.AnchorXml.Should().Be(sourceSnapshot.AnchorXml);
            outputSnapshot.ImageContentType.Should().Be("image/png");
            using var outputImage = Image.Load<Rgba32>(outputSnapshot.ImageBytes);
            outputImage[0, 0].A.Should().Be(0);
            outputImage[32, 32].A.Should().BeGreaterThan((byte)220);
            if (string.Equals(extension, ".png", StringComparison.Ordinal))
            {
                outputImage[17, 32].A.Should().BeInRange((byte)1, (byte)254);
                outputImage[17, 32].G.Should().BeLessThan((byte)180);
            }
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public void Builder_does_not_treat_a_single_transparent_pixel_as_a_transparent_background()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var sealPath = Path.Combine(fixture.DirectoryPath, "almost-opaque-seal.png");
        using (var seal = new Image<Rgba32>(64, 64, Color.White))
        {
            for (var y = 20; y < 44; y++)
            {
                for (var x = 20; x < 44; x++)
                {
                    seal[x, y] = new Rgba32(210, 25, 35, 255);
                }
            }

            seal[0, 0] = new Rgba32(255, 255, 255, 0);
            seal.SaveAsPng(sealPath);
        }

        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            DeclarantCompanyName = "伪透明印章公司",
            SealImagePath = sealPath,
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            outputSnapshot.ImageContentType.Should().Be("image/png");
            outputSnapshot.ImageBytes.Should().NotEqual(File.ReadAllBytes(sealPath));
            using var outputImage = Image.Load<Rgba32>(outputSnapshot.ImageBytes);
            outputImage[1, 1].A.Should().Be(0);
            outputImage[32, 32].A.Should().BeGreaterThan((byte)220);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public void Builder_uses_detected_raster_format_when_filename_extension_is_wrong()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var sealPath = Path.Combine(fixture.DirectoryPath, "transparent-seal.jpg");
        var transparentPngBytes = CreateTransparentSealBytes();
        File.WriteAllBytes(sealPath, transparentPngBytes);
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            DeclarantCompanyName = "格式校验印章公司",
            SealImagePath = sealPath,
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            outputSnapshot.ImageContentType.Should().Be("image/png");
            outputSnapshot.ImageBytes.Should().Equal(transparentPngBytes);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public void Builder_rejects_blank_opaque_seal_instead_of_embedding_an_empty_image()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var sealPath = Path.Combine(fixture.DirectoryPath, "blank-seal.png");
        using (var seal = new Image<Rgba32>(64, 64, Color.White))
        {
            seal.SaveAsPng(sealPath);
        }

        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            DeclarantCompanyName = "空白印章公司",
            SealImagePath = sealPath,
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var action = () => new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);

        action.Should().Throw<InvalidDataException>()
            .WithMessage("*未识别到清晰的印章前景和透明背景*");
    }

    [Fact]
    public void Builder_rejects_declarant_change_without_matching_seal()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            DeclarantCompanyName = "另一家公司",
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var action = () => new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("声明公司与模板印章不一致，请配置印章。");
    }

    [Fact]
    public void Builder_rejects_template_when_exact_hit_count_does_not_match()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate(includeDramaTitle: false);
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var action = () => new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);

        action.Should().Throw<InvalidDataException>()
            .WithMessage("*改写后剧名应命中 1 处，实际命中 0 处*");
    }

    [Fact]
    public async Task Pdf_render_uses_wps_first_then_libreoffice_fallback_and_atomically_replaces_output()
    {
        using var fixture = new ProofTemplateFixture();
        var docxPath = fixture.CreateTemplate();
        var outputPath = Path.Combine(fixture.DirectoryPath, TikTokProofMaterialService.ProofPdfFileName);
        await File.WriteAllTextAsync(outputPath, "old-pdf");
        var calls = new List<string>();
        var wps = new StubRenderer("WPS", (_, _, _) =>
        {
            calls.Add("WPS");
            throw new InvalidOperationException("wps unavailable");
        });
        var libreOffice = new StubRenderer("LibreOffice", async (_, path, ct) =>
        {
            calls.Add("LibreOffice");
            await File.WriteAllBytesAsync(path, "%PDF-1.7\nvalid"u8.ToArray(), ct);
        });
        var service = new TikTokProofMaterialPdfRenderService(wps, libreOffice);

        var result = await service.RenderAsync(docxPath, outputPath, new() { AllowLibreOfficeFallback = true });

        calls.Should().Equal("WPS", "LibreOffice");
        result.RendererName.Should().Be("LibreOffice");
        File.ReadAllBytes(outputPath).Take(5).Should().Equal("%PDF-"u8.ToArray());
        Directory.EnumerateFiles(fixture.DirectoryPath, "*.tmp.pdf").Should().BeEmpty();
    }

    [Fact]
    public async Task Built_in_pdf_failure_keeps_the_previous_file_and_does_not_start_office()
    {
        using var fixture = new ProofTemplateFixture();
        var docx = fixture.CreateTemplate();
        var output = Path.Combine(fixture.DirectoryPath, TikTokProofMaterialService.ProofPdfFileName);
        await File.WriteAllTextAsync(output, "%PDF-1.4\nprevious");
        var calls = 0;
        var office = new StubRenderer("外部组件", (_, _, _) =>
        {
            calls++;
            return Task.CompletedTask;
        });
        var builtIn = new StubRenderer("内置 PDF", (_, _, _) => throw new InvalidDataException("模板错误"));
        var renderer = new TikTokProofMaterialPdfRenderService(office, office, builtIn);
        var action = () => renderer.RenderAsync(docx, output, new()
        {
            PreferredRenderer = TikTokProofMaterialPdfRendererPreference.BuiltIn,
            AllowLibreOfficeFallback = true,
        });

        var failure = await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*内置 PDF*模板错误*");
        failure.Which.InnerException.Should().BeOfType<InvalidDataException>();
        calls.Should().Be(0);
        (await File.ReadAllTextAsync(output)).Should().Be("%PDF-1.4\nprevious");
    }

    [Fact]
    public async Task Pdf_render_keeps_existing_output_when_all_renderers_fail_validation()
    {
        using var fixture = new ProofTemplateFixture();
        var docxPath = fixture.CreateTemplate();
        var outputPath = Path.Combine(fixture.DirectoryPath, TikTokProofMaterialService.ProofPdfFileName);
        var originalBytes = "%PDF-1.4\nold-valid"u8.ToArray();
        await File.WriteAllBytesAsync(outputPath, originalBytes);
        var wps = new StubRenderer("WPS", (_, path, _) =>
        {
            File.WriteAllText(path, "not a pdf");
            return Task.CompletedTask;
        });
        var libreOffice = new StubRenderer("LibreOffice", (_, _, _) =>
            throw new InvalidOperationException("fallback unavailable"));
        var service = new TikTokProofMaterialPdfRenderService(wps, libreOffice);

        var action = () => service.RenderAsync(docxPath, outputPath, new() { AllowLibreOfficeFallback = true });

        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*WPS*LibreOffice*");
        File.ReadAllBytes(outputPath).Should().Equal(originalBytes);
    }

    [Fact]
    public void Pdf_validation_rejects_files_over_platform_limit()
    {
        using var fixture = new ProofTemplateFixture();
        var outputPath = Path.Combine(fixture.DirectoryPath, TikTokProofMaterialService.ProofPdfFileName);
        using (var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write("%PDF-"u8);
            stream.SetLength(TikTokProofMaterialPdfRenderService.MaxPlatformPdfBytes + 1);
        }

        var action = () => TikTokProofMaterialPdfRenderService.ValidatePdf(outputPath);

        action.Should().Throw<InvalidDataException>()
            .WithMessage("*超过 TikTok 平台 10 MB 限制*");
    }

    [Fact]
    public async Task Wps_renderer_uses_direct_sta_com_automation_without_powershell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new ProofTemplateFixture();
        var docxPath = fixture.CreateTemplate();
        var outputPath = Path.Combine(fixture.DirectoryPath, "direct-com.pdf");
        var wpsPath = Path.Combine(fixture.DirectoryPath, "wps.exe");
        await File.WriteAllBytesAsync(wpsPath, []);
        ApartmentState? apartmentState = null;
        string? capturedDocxPath = null;
        string? capturedOutputPath = null;
        string? capturedWpsPath = null;
        var automation = new StubWpsProofMaterialAutomation((docx, output, wps, _) =>
        {
            apartmentState = Thread.CurrentThread.GetApartmentState();
            capturedDocxPath = docx;
            capturedOutputPath = output;
            capturedWpsPath = wps;
            File.WriteAllBytes(output, "%PDF-1.4\n"u8.ToArray());
        });
        var renderer = new WpsProofMaterialPdfRenderer(automation);

        await renderer.RenderAsync(
            docxPath,
            outputPath,
            new TikTokProofMaterialPdfRenderOptions
            {
                WpsExecutablePath = wpsPath,
                Timeout = TimeSpan.FromSeconds(5),
            },
            CancellationToken.None);

        apartmentState.Should().Be(ApartmentState.STA);
        capturedDocxPath.Should().Be(Path.GetFullPath(docxPath));
        capturedOutputPath.Should().Be(Path.GetFullPath(outputPath));
        capturedWpsPath.Should().Be(Path.GetFullPath(wpsPath));
        File.Exists(outputPath).Should().BeTrue();
        WpsProofMaterialComAutomation.ProgIds.Should().Equal("KWPS.Application", "wps.Application");
    }

    [Fact]
    public async Task Concurrent_pdf_render_waits_for_wps_instead_of_requiring_libreoffice()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = new ProofTemplateFixture();
        var docxPath = fixture.CreateTemplate();
        var firstOutput = Path.Combine(fixture.DirectoryPath, "first.pdf");
        var secondOutput = Path.Combine(fixture.DirectoryPath, "second.pdf");
        using var wpsEntered = new ManualResetEventSlim(false);
        using var releaseWps = new ManualResetEventSlim(false);
        var automation = new StubWpsProofMaterialAutomation((_, output, _, ct) =>
        {
            wpsEntered.Set();
            releaseWps.Wait(ct);
            File.WriteAllBytes(output, "%PDF-1.4\nwps"u8.ToArray());
        });
        var wps = new WpsProofMaterialPdfRenderer(automation);
        var libreOfficeCalls = 0;
        var libreOffice = new StubRenderer("LibreOffice", async (_, output, ct) =>
        {
            Interlocked.Increment(ref libreOfficeCalls);
            await File.WriteAllBytesAsync(output, "%PDF-1.7\nlibreoffice"u8.ToArray(), ct);
        });
        var service = new TikTokProofMaterialPdfRenderService(wps, libreOffice);

        var first = service.RenderAsync(docxPath, firstOutput);
        wpsEntered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        var second = service.RenderAsync(docxPath, secondOutput);
        try
        {
            await Task.Delay(100);
            second.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseWps.Set();
        }

        var results = await Task.WhenAll(first, second);
        var firstResult = results[0];
        firstResult.RendererName.Should().Be("WPS");
        results[1].RendererName.Should().Be("WPS");
        libreOfficeCalls.Should().Be(0);
        File.Exists(firstOutput).Should().BeTrue();
        File.Exists(secondOutput).Should().BeTrue();
    }

    [Fact]
    public void Queue_request_requires_new_title_and_never_falls_back_to_original_title()
    {
        var item = new QueueProjectItem
        {
            ProjectDir = Path.GetTempPath(),
            OriginalTitle = "原剧名",
            NewTitle = "",
        };
        var settings = new ClientSettings();
        var account = new TikTokAccountProfile { TiktokProofCopyrightCompanyName = "版权公司" };

        var action = () => TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*改写后剧名不能为空*");
    }

    [Fact]
    public void Queue_request_reports_missing_bound_account_before_proof_configuration_fields()
    {
        var item = new QueueProjectItem
        {
            AccountProfileId = "acct-deleted",
            AccountProfileName = "已删除账号",
            NewTitle = "改写后剧名",
        };

        var action = () => TikTokProofMaterialService.CreateQueueRequest(
            item,
            new ClientSettings(),
            account: null,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 17));

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*未找到*绑定账号*")
            .WithMessage("*acct-deleted*");
    }

    [Fact]
    public void Account_profile_reads_legacy_subject_json_into_copyright_company_and_writes_only_canonical_name()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };
        var account = JsonSerializer.Deserialize<TikTokAccountProfile>(
            """{"tiktokProofSubjectCompanyName":"旧版权公司"}""",
            options)!;

        account.TiktokProofCopyrightCompanyName.Should().Be("旧版权公司");
        account.TiktokProofSubjectCompanyName.Should().Be("旧版权公司");

        var serialized = JsonSerializer.Serialize(account, options);
        using var document = JsonDocument.Parse(serialized);
        document.RootElement.GetProperty("tiktokProofCopyrightCompanyName").GetString()
            .Should().Be("旧版权公司");
        document.RootElement.TryGetProperty("tiktokProofSubjectCompanyName", out _).Should().BeFalse();
    }

    [Fact]
    public void Queue_request_uses_account_level_proof_configuration_before_legacy_globals()
    {
        using var fixture = new ProofTemplateFixture();
        var item = new QueueProjectItem { NewTitle = "账号配置剧名" };
        var settings = new ClientSettings
        {
            TiktokProofTemplateDocxPath = fixture.CreateTemplate(),
            TiktokProofDeclarantCompanyName = "旧全局声明公司",
            TiktokProofSealPath = @"C:\legacy\seal.png",
            TiktokProofWpsPath = @"C:\WPS\wps.exe",
        };
        var account = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "账号版权公司",
            TiktokProofDeclarantCompanyName = "账号声明公司",
            TiktokProofSealPath = @"C:\account\seal.png",
            TiktokProofAccountConfigMigrated = true,
        };

        var request = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));

        request.CopyrightCompanyName.Should().Be("账号版权公司");
        request.DeclarantCompanyName.Should().Be("账号声明公司");
        request.SealImagePath.Should().Be(@"C:\account\seal.png");
        request.WpsExecutablePath.Should().Be(@"C:\WPS\wps.exe");
        request.GenerateSourceFileScreenshots.Should().BeFalse();
        request.GenerateAiGenerationScreenshots.Should().BeFalse();
        request.GenerateEditingProjectFiles.Should().BeFalse();
    }

    [Fact]
    public void Queue_request_enables_screenshot_outputs_only_for_selected_material_types()
    {
        using var fixture = new ProofTemplateFixture();
        var item = new QueueProjectItem { NewTitle = "勾选材料剧名" };
        var settings = new ClientSettings
        {
            TiktokProofTemplateDocxPath = fixture.CreateTemplate(),
        };
        var account = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "版权公司",
            TiktokProofDeclarantCompanyName = "声明公司",
            TiktokProofAccountConfigMigrated = true,
            TiktokCopyrightMaterialTypes =
            [
                TikTokPublishConstants.ProductionAgreementMaterialType,
                TikTokPublishConstants.SourceFileInformationMaterialType,
            ],
        };

        var request = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));

        request.GenerateSourceFileScreenshots.Should().BeTrue();
        request.IncludeSourceInfoRoleVector.Should().BeFalse();
        request.IncludeSourceInfoRoleSceneScreenshot.Should().BeFalse();
        request.GenerateAiGenerationScreenshots.Should().BeFalse();
        request.GenerateEditingProjectFiles.Should().BeFalse();

        account.TiktokCopyrightMaterialTypes =
        [
            TikTokPublishConstants.ProductionAgreementMaterialType,
            TikTokPublishConstants.AiGenerationScreenshotsMaterialType,
            TikTokPublishConstants.SourceFileInformationMaterialType,
            TikTokPublishConstants.EditingProjectFilesMaterialType,
        ];
        var both = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));
        both.GenerateSourceFileScreenshots.Should().BeTrue();
        both.GenerateAiGenerationScreenshots.Should().BeTrue();
        both.GenerateEditingProjectFiles.Should().BeTrue();

        TikTokProofMaterialService.ComputeFingerprint(request)
            .Should().NotBe(TikTokProofMaterialService.ComputeFingerprint(both));

        account.TiktokUploadSourceInfoRoleVector = true;
        var withRoleVector = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));
        withRoleVector.IncludeSourceInfoRoleVector.Should().BeTrue();
        TikTokProofMaterialService.ComputeFingerprint(withRoleVector)
            .Should().NotBe(TikTokProofMaterialService.ComputeFingerprint(both));

        account.TiktokUploadSourceInfoRoleSceneScreenshot = true;
        var withOptionalSourceScreenshot = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));
        withOptionalSourceScreenshot.IncludeSourceInfoRoleSceneScreenshot.Should().BeTrue();
        TikTokProofMaterialService.ComputeFingerprint(withOptionalSourceScreenshot)
            .Should().NotBe(TikTokProofMaterialService.ComputeFingerprint(both));
    }

    [Fact]
    public void Builder_supports_new_builtin_template_with_tiktok_recipient_format()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = TikTokProofMaterialTemplateProvider.ResolveTemplatePath(
            null,
            fixture.DirectoryPath);
        var request = new TikTokProofMaterialRequest(
            templatePath,
            Path.Combine(fixture.DirectoryPath, "proof.pdf"),
            "TikTok Inc.",
            TikTokProofMaterialDocumentBuilder.TemplateDeclarantCompanyName,
            "新剧名",
            new DateOnly(2026, 8, 11))
        {
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var snapshot = ReadDocumentSnapshot(result.DocxPath);
            snapshot.Text.Should().Contain("致：TikTok Inc.（下称 “贵方”）");
            snapshot.Text.Should().Contain("剧名暂定【新剧名】");
            snapshot.Text.Should().NotContain(TikTokProofMaterialDocumentBuilder.TemplateDramaTitle);
            result.Replacements.Should().Be(
                new TikTokProofMaterialReplacementCounts(1, 2, 1, 1, 0));
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Fact]
    public async Task Auxiliary_only_materials_reuse_existing_outputs_without_source_info_package()
    {
        var workspace = Path.Combine(Path.GetTempPath(), $"proof-auxiliary-{Guid.NewGuid():N}");
        var workflow = Path.Combine(workspace, "workflow", "辅助材料剧");
        Directory.CreateDirectory(workflow);
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        foreach (var path in TikTokAiGenerationScreenshotService.GetExpectedOutputPaths(workflow))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, png);
        }

        var frames = TikTokAiGenerationScreenshotService.GetRetainedFramesDirectory(workflow);
        Directory.CreateDirectory(frames);
        File.WriteAllBytes(Path.Combine(frames, "frame-01.jpg"), png);
        File.WriteAllText(
            TikTokAiGenerationScreenshotService.GetRetainedFramesManifestPath(workflow),
            JsonSerializer.Serialize(new
            {
                version = TikTokAiGenerationScreenshotService.RetainedFramesVersion,
                screenshot_version = TikTokAiGenerationScreenshotService.ScreenshotVersion,
                frame_count = 1,
                frames = new[] { new { file = "frame-01.jpg" } },
            }));

        var projectImages = TikTokProjectImageService.GetOutputDirectory(workflow);
        Directory.CreateDirectory(projectImages);
        for (var index = 1; index <= 4; index++)
            File.WriteAllBytes(Path.Combine(projectImages, $"工程图_{index}.png"), png);

        var item = new QueueProjectItem
        {
            ProjectDir = workflow,
            NewTitle = "辅助材料剧",
            ProofMaterialStatementDate = "2026-11-06",
        };
        var account = new TikTokAccountProfile
        {
            TiktokProofAccountConfigMigrated = true,
            TiktokCopyrightMaterialTypes =
            [
                TikTokPublishConstants.AiGenerationScreenshotsMaterialType,
                TikTokPublishConstants.EditingProjectFilesMaterialType,
            ],
        };
        var settings = new ClientSettings { TiktokProjectImageCount = 4 };
        var runOptions = new QueueRunOptions
        {
            EnabledSteps =
            [
                QueueStepRegistry.Download,
                QueueStepRegistry.RewriteInfo,
                QueueStepRegistry.GenerateProofMaterial,
                QueueStepRegistry.UploadSeries,
            ],
        };
        var request = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            workflow,
            new DateOnly(2026, 11, 6));
        var selection = TikTokSourceFileInfoPackageSelection.FromEnabledSteps(
            runOptions.EnabledSteps,
            request.IncludeSourceInfoRoleVector,
            request.IncludeSourceInfoRoleSceneScreenshot);
        TikTokProofMaterialService.SaveState(
            ProjectWorkspaceService.LoadContext(workflow),
            request,
            TikTokProofMaterialService.ComputeComponentFingerprints(request, selection),
            new TikTokProofMaterialResult(
                string.Empty,
                null,
                string.Empty,
                new TikTokProofMaterialReplacementCounts(0, 0, 0, 0, 0)),
            coreCompleted: false,
            sourceFileScreenshotsCompleted: false,
            aiGenerationScreenshotsCompleted: true,
            editingProjectFilesCompleted: true);

        var logs = new List<string>();
        try
        {
            var result = await TikTokProofMaterialService.GenerateAsync(
                item,
                settings,
                account,
                forceRerun: false,
                logs.Add,
                CancellationToken.None,
                runOptions: runOptions);

            result.PdfPath.Should().BeEmpty();
            logs.Should().Contain(line => line.Contains("原始文件或素材文件信息") && line.Contains("未选择"));
            logs.Should().Contain(line => line.Contains("证明材料任务完成"));
            logs.Should().NotContain(line => line.Contains("至少需要 4 个文件"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void Queue_request_does_not_require_agreement_inputs_for_auxiliary_only_materials()
    {
        var item = new QueueProjectItem { NewTitle = "辅助材料剧名" };
        var account = new TikTokAccountProfile
        {
            TiktokProofSealPath = @"Z:\missing\seal-directory",
            TiktokProofAccountConfigMigrated = true,
            TiktokCopyrightMaterialTypes =
            [
                TikTokPublishConstants.AiGenerationScreenshotsMaterialType,
                TikTokPublishConstants.EditingProjectFilesMaterialType,
            ],
        };

        var request = TikTokProofMaterialService.CreateQueueRequest(
            item,
            new ClientSettings { TiktokProofTemplateDocxPath = @"Z:\missing\template.docx" },
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 8, 8));

        request.GenerateProductionAgreement.Should().BeFalse();
        request.TemplateDocxPath.Should().BeEmpty();
        request.GenerateAiGenerationScreenshots.Should().BeTrue();
        request.GenerateEditingProjectFiles.Should().BeTrue();
        request.GenerateSourceFileScreenshots.Should().BeFalse();
    }

    [Fact]
    public void Queue_request_resolves_seal_png_from_configured_directory()
    {
        using var fixture = new ProofTemplateFixture();
        var sealDirectory = Path.Combine(fixture.DirectoryPath, "company-seal");
        Directory.CreateDirectory(sealDirectory);
        var sealPath = Path.Combine(sealDirectory, "seal.png");
        File.WriteAllBytes(sealPath, ReplacementSealBytes);
        File.WriteAllBytes(Path.Combine(sealDirectory, "other.jpg"), ReplacementSealBytes);
        var settings = new ClientSettings
        {
            TiktokProofTemplateDocxPath = fixture.CreateTemplate(),
        };
        var account = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "账号版权公司",
            TiktokProofDeclarantCompanyName = "账号声明公司",
            TiktokProofSealPath = sealDirectory,
            TiktokProofAccountConfigMigrated = true,
        };

        var request = TikTokProofMaterialService.CreateQueueRequest(
            new QueueProjectItem { NewTitle = "目录印章剧名" },
            settings,
            account,
            fixture.DirectoryPath,
            new DateOnly(2026, 7, 14));

        request.SealImagePath.Should().Be(sealPath);
        TikTokProofMaterialService.ComputeFingerprint(request).Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Queue_request_rejects_ambiguous_seal_directory_with_actionable_path()
    {
        using var fixture = new ProofTemplateFixture();
        var sealDirectory = Path.Combine(fixture.DirectoryPath, "ambiguous-seals");
        Directory.CreateDirectory(sealDirectory);
        File.WriteAllBytes(Path.Combine(sealDirectory, "first.png"), ReplacementSealBytes);
        File.WriteAllBytes(Path.Combine(sealDirectory, "second.jpg"), ReplacementSealBytes);
        var settings = new ClientSettings
        {
            TiktokProofTemplateDocxPath = fixture.CreateTemplate(),
        };
        var account = new TikTokAccountProfile
        {
            TiktokProofSealPath = sealDirectory,
            TiktokProofAccountConfigMigrated = true,
        };

        var action = () => TikTokProofMaterialService.CreateQueueRequest(
            new QueueProjectItem { NewTitle = "多印章剧名" },
            settings,
            account,
            fixture.DirectoryPath,
            new DateOnly(2026, 7, 14));

        action.Should().Throw<InvalidOperationException>()
            .WithMessage($"*找到 2 个候选图片*{sealDirectory}*选择具体的印章图片文件*");
    }

    [Fact]
    public void Fingerprint_missing_inputs_report_file_kind_and_full_path()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var missingSealPath = Path.Combine(fixture.DirectoryPath, "missing-seal.png");
        var missingTemplatePath = Path.Combine(fixture.DirectoryPath, "missing-template.docx");
        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            SealImagePath = missingSealPath,
        };

        var sealAction = () => TikTokProofMaterialService.ComputeFingerprint(request);
        var templateAction = () => TikTokProofMaterialService.ComputeFingerprint(
            request with { TemplateDocxPath = missingTemplatePath, SealImagePath = string.Empty });

        sealAction.Should().Throw<FileNotFoundException>()
            .WithMessage($"*证明材料印章图片不存在：{missingSealPath}*");
        templateAction.Should().Throw<FileNotFoundException>()
            .WithMessage($"*证明材料 Word 模板不存在：{missingTemplatePath}*");
    }

    [Fact]
    public void Queue_requests_keep_proof_material_configuration_isolated_between_accounts()
    {
        using var fixture = new ProofTemplateFixture();
        var item = new QueueProjectItem { NewTitle = "账号独立配置剧名" };
        var settings = new ClientSettings
        {
            TiktokProofTemplateDocxPath = fixture.CreateTemplate(),
        };
        var firstAccount = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "甲方版权公司",
            TiktokProofDeclarantCompanyName = "甲方本公司",
            TiktokProofSealPath = @"C:\accounts\first-seal.png",
            TiktokProofAccountConfigMigrated = true,
        };
        var secondAccount = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "乙方版权公司",
            TiktokProofDeclarantCompanyName = "乙方本公司",
            TiktokProofSealPath = @"C:\accounts\second-seal.png",
            TiktokProofAccountConfigMigrated = true,
        };

        var firstRequest = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            firstAccount,
            Path.Combine(Path.GetTempPath(), "first"),
            new DateOnly(2026, 7, 14));
        var secondRequest = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            secondAccount,
            Path.Combine(Path.GetTempPath(), "second"),
            new DateOnly(2026, 7, 14));

        firstRequest.CopyrightCompanyName.Should().Be("甲方版权公司");
        firstRequest.DeclarantCompanyName.Should().Be("甲方本公司");
        firstRequest.SealImagePath.Should().Be(@"C:\accounts\first-seal.png");
        secondRequest.CopyrightCompanyName.Should().Be("乙方版权公司");
        secondRequest.DeclarantCompanyName.Should().Be("乙方本公司");
        secondRequest.SealImagePath.Should().Be(@"C:\accounts\second-seal.png");
    }

    [Fact]
    public void Queue_request_uses_restored_archive_date_for_proof_material()
    {
        var item = new QueueProjectItem
        {
            NewTitle = "归档回退剧名",
            ProofMaterialStatementDate = "2026-07-18",
        };
        var account = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "版权公司",
            TiktokProofDeclarantCompanyName = "声明公司",
            TiktokProofAccountConfigMigrated = true,
        };

        var request = TikTokProofMaterialService.CreateQueueRequest(
            item,
            new ClientSettings(),
            account,
            Path.GetTempPath());

        request.StatementDate.Should().Be(new DateOnly(2026, 7, 18));
    }

    [Theory]
    [InlineData(64, 32)]
    [InlineData(32, 64)]
    public void Builder_pads_non_square_seal_with_transparency_and_clears_template_crop(
        int width,
        int height)
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate(sealCrop: 745);
        var sealPath = Path.Combine(fixture.DirectoryPath, $"seal-{width}x{height}.png");
        using (var seal = new Image<Rgba32>(width, height, new Rgba32(0, 0, 0, 0)))
        {
            for (var y = height / 8; y < height * 7 / 8; y++)
            {
                for (var x = width / 8; x < width * 7 / 8; x++)
                    seal[x, y] = new Rgba32(220, 20, 30, 255);
            }

            seal.SaveAsPng(sealPath);
        }

        var request = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "proof.pdf")) with
        {
            DeclarantCompanyName = "Wide Seal Company",
            SealImagePath = sealPath,
            TemporaryDirectory = fixture.DirectoryPath,
        };

        var result = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(request);
        try
        {
            var outputSnapshot = ReadDocumentSnapshot(result.DocxPath);
            outputSnapshot.AnchorXml.Should().NotContain("srcRect");
            using var outputImage = Image.Load<Rgba32>(outputSnapshot.ImageBytes);
            outputImage.Width.Should().Be(64);
            outputImage.Height.Should().Be(64);
            outputImage[32, 0].A.Should().Be(0);
            outputImage[32, 32].A.Should().Be(255);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(result.WorkingDirectory);
        }
    }

    [Theory]
    [InlineData("2026-07-18", 2026, 7, 18)]
    [InlineData("", 0, 0, 0)]
    [InlineData("2026/07/18", 0, 0, 0)]
    public void Copyright_completion_reuses_statement_date_recorded_with_existing_material(
        string value,
        int year,
        int month,
        int day)
    {
        var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["statement_date"] = value,
            }))!;

        var result = TikTokProofMaterialService.ResolveExistingStatementDate(state);

        if (year == 0)
            result.Should().BeNull();
        else
            result.Should().Be(new DateOnly(year, month, day));
    }

    [Fact]
    public void Queue_generation_reuses_existing_statement_date_when_queue_item_has_no_date()
    {
        var item = new QueueProjectItem
        {
            NewTitle = "复用日期剧名",
            ProofMaterialStatementDate = "",
        };
        var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["statement_date"] = "2026-07-15",
            }))!;

        var result = TikTokProofMaterialService.ResolveStatementDate(item, state);

        result.Should().Be(new DateOnly(2026, 7, 15));
    }

    [Fact]
    public void Queue_statement_date_overrides_existing_material_state_date()
    {
        var item = new QueueProjectItem
        {
            NewTitle = "固定日期剧名",
            ProofMaterialStatementDate = "2026-07-18",
        };
        var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["statement_date"] = "2026-07-15",
            }))!;

        var result = TikTokProofMaterialService.ResolveStatementDate(item, state);

        result.Should().Be(new DateOnly(2026, 7, 18));
    }

    [Fact]
    public void Explicit_statement_date_overrides_restored_archive_date()
    {
        var item = new QueueProjectItem
        {
            NewTitle = "测试剧名",
            ProofMaterialStatementDate = "2026-07-18",
        };
        var account = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "版权公司",
            TiktokProofDeclarantCompanyName = "声明公司",
            TiktokProofAccountConfigMigrated = true,
        };

        var request = TikTokProofMaterialService.CreateQueueRequest(
            item,
            new ClientSettings(),
            account,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 17));

        request.StatementDate.Should().Be(new DateOnly(2026, 7, 17));
    }

    [Fact]
    public void Queue_request_uses_legacy_globals_only_until_account_config_is_migrated()
    {
        using var fixture = new ProofTemplateFixture();
        var item = new QueueProjectItem { NewTitle = "兼容剧名" };
        var settings = new ClientSettings
        {
            TiktokProofTemplateDocxPath = fixture.CreateTemplate(),
            TiktokProofDeclarantCompanyName = "旧全局声明公司",
            TiktokProofSealPath = @"C:\legacy\seal.png",
        };
        var legacyAccount = new TikTokAccountProfile
        {
            TiktokProofSubjectCompanyName = "旧账号版权公司",
            TiktokProofAccountConfigMigrated = false,
        };

        var legacyRequest = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            legacyAccount,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));
        legacyRequest.CopyrightCompanyName.Should().Be("旧账号版权公司");
        legacyRequest.DeclarantCompanyName.Should().Be("旧全局声明公司");
        legacyRequest.SealImagePath.Should().Be(@"C:\legacy\seal.png");

        legacyAccount.TiktokProofAccountConfigMigrated = true;
        var migratedRequest = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            legacyAccount,
            Path.GetTempPath(),
            new DateOnly(2026, 7, 14));
        migratedRequest.DeclarantCompanyName.Should().BeEmpty();
        migratedRequest.SealImagePath.Should().BeEmpty();
    }

    [Fact]
    public void Account_store_migrates_legacy_global_values_once_without_overwriting_account_values()
    {
        var account = new TikTokAccountProfile
        {
            TiktokProofCopyrightCompanyName = "旧账号版权公司",
            TiktokProofDeclarantCompanyName = "账号已有声明公司",
            TiktokProofSealPath = "",
            TiktokProofAccountConfigMigrated = false,
        };
        var legacySettings = new ClientSettings
        {
            TiktokProofDeclarantCompanyName = "旧全局声明公司",
            TiktokProofSealPath = @"C:\legacy\seal.png",
        };

        AccountStore.ApplyLegacyProofMaterialConfig([account], legacySettings).Should().BeTrue();
        account.TiktokProofDeclarantCompanyName.Should().Be("账号已有声明公司");
        account.TiktokProofSealPath.Should().Be(@"C:\legacy\seal.png");
        account.TiktokProofAccountConfigMigrated.Should().BeTrue();

        legacySettings.TiktokProofSealPath = @"C:\changed\seal.png";
        AccountStore.ApplyLegacyProofMaterialConfig([account], legacySettings).Should().BeFalse();
        account.TiktokProofSealPath.Should().Be(@"C:\legacy\seal.png");
    }

    [Fact]
    public void Account_store_marks_new_profile_skeleton_as_account_configured()
    {
        var method = typeof(AccountStore).GetMethod(
            "CreateProfileSkeleton",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);

        var account = (TikTokAccountProfile)method!.Invoke(null, ["acct-test", "测试账号"])!;

        account.TiktokProofAccountConfigMigrated.Should().BeTrue();
    }

    [Fact]
    public void Account_store_generates_unique_ids_instead_of_reusing_default_after_reset()
    {
        var ids = Enumerable.Range(0, 8)
            .Select(_ => AccountStore.CreateAccountId())
            .ToArray();

        ids.Should().OnlyContain(id => id.StartsWith("acct-", StringComparison.Ordinal));
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().NotContain("default");
    }

    [Fact]
    public void Fingerprint_changes_with_date_renderer_wps_path_and_china_date_uses_utc_plus_eight()
    {
        using var fixture = new ProofTemplateFixture();
        var templatePath = fixture.CreateTemplate();
        var first = CreateRequest(templatePath, Path.Combine(fixture.DirectoryPath, "证明材料.pdf"));
        var nextDay = first with { StatementDate = new DateOnly(2026, 7, 15) };
        var libreOffice = first with
        {
            PreferredPdfRenderer = TikTokProofMaterialPdfRendererPreference.LibreOffice,
        };
        var customWps = first with { WpsExecutablePath = @"C:\WPS\wps.exe" };

        TikTokProofMaterialService.ComputeFingerprint(first)
            .Should().NotBe(TikTokProofMaterialService.ComputeFingerprint(nextDay));
        TikTokProofMaterialService.ComputeFingerprint(first)
            .Should().NotBe(TikTokProofMaterialService.ComputeFingerprint(libreOffice));
        TikTokProofMaterialService.ComputeFingerprint(first)
            .Should().NotBe(TikTokProofMaterialService.ComputeFingerprint(customWps));
        TikTokProofMaterialService.GetChinaToday(
                new FixedTimeProvider(new DateTimeOffset(2026, 7, 13, 16, 30, 0, TimeSpan.Zero)))
            .Should().Be(new DateOnly(2026, 7, 14));
    }

    [Fact]
    public void Component_fingerprints_isolate_template_and_source_selection_changes()
    {
        using var fixture = new ProofTemplateFixture();
        var firstTemplate = fixture.CreateTemplate();
        var secondTemplate = Path.Combine(fixture.DirectoryPath, "second-template.docx");
        File.Copy(firstTemplate, secondTemplate);
        File.AppendAllText(secondTemplate, "template-change");
        var request = CreateRequest(firstTemplate, Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            GenerateSourceFileScreenshots = true,
            GenerateAiGenerationScreenshots = true,
            GenerateEditingProjectFiles = true,
        };
        var selection = new TikTokSourceFileInfoPackageSelection(
            IncludeOutline: true,
            IncludeScript: true,
            IncludeRoleVector: false,
            IncludeRoleSceneScreenshot: false);
        var original = TikTokProofMaterialService.ComputeComponentFingerprints(request, selection);

        var templateChanged = TikTokProofMaterialService.ComputeComponentFingerprints(
            request with { TemplateDocxPath = secondTemplate },
            selection);
        templateChanged.Core.Should().NotBe(original.Core);
        templateChanged.SourceInfo.Should().Be(original.SourceInfo);
        templateChanged.AiScreenshots.Should().Be(original.AiScreenshots);
        templateChanged.EditingProject.Should().Be(original.EditingProject);

        var selectionChanged = TikTokProofMaterialService.ComputeComponentFingerprints(
            request,
            selection with { IncludeRoleVector = true });
        selectionChanged.Core.Should().Be(original.Core);
        selectionChanged.SourceInfo.Should().NotBe(original.SourceInfo);
        selectionChanged.AiScreenshots.Should().Be(original.AiScreenshots);
        selectionChanged.EditingProject.Should().Be(original.EditingProject);
    }

    [Fact]
    public void Component_fingerprints_track_title_per_title_bearing_material()
    {
        using var fixture = new ProofTemplateFixture();
        var request = CreateRequest(
            fixture.CreateTemplate(),
            Path.Combine(fixture.DirectoryPath, "证明材料.pdf")) with
        {
            GenerateSourceFileScreenshots = true,
            GenerateAiGenerationScreenshots = true,
            GenerateEditingProjectFiles = true,
        };
        var selection = TikTokSourceFileInfoPackageSelection.LegacyDefault();
        var before = TikTokProofMaterialService.ComputeComponentFingerprints(request, selection);
        var after = TikTokProofMaterialService.ComputeComponentFingerprints(
            request with { DramaTitle = "另一个新剧名" },
            selection);

        after.Core.Should().NotBe(before.Core);
        after.SourceInfo.Should().NotBe(before.SourceInfo);
        after.AiScreenshots.Should().NotBe(before.AiScreenshots);
        after.EditingProject.Should().NotBe(before.EditingProject);
    }

    [Fact]
    public void Queue_request_uses_system_template_for_accounts_with_legacy_overrides()
    {
        using var fixture = new ProofTemplateFixture();
        var accountTemplate = fixture.CreateTemplate();
        var globalTemplate = fixture.CreateTemplate();
        var item = new QueueProjectItem { NewTitle = "分账号模板" };
        var settings = new ClientSettings { TiktokProofTemplateDocxPath = globalTemplate };
        var account = new TikTokAccountProfile
        {
            Name = "张莉",
            TiktokProofTemplateDocxPath = accountTemplate,
            TiktokProofAccountConfigMigrated = true,
        };

        var shared = TikTokProofMaterialService.CreateQueueRequest(
            item, settings, account, fixture.DirectoryPath, new DateOnly(2026, 11, 10));
        shared.TemplateDocxPath.Should().Be(Path.GetFullPath(globalTemplate));

        account.TiktokProofTemplateDocxPath = Path.Combine(fixture.DirectoryPath, "missing.docx");
        var withMissingLegacyTemplate = TikTokProofMaterialService.CreateQueueRequest(
            item, settings, account, fixture.DirectoryPath, new DateOnly(2026, 11, 10));
        withMissingLegacyTemplate.TemplateDocxPath.Should().Be(Path.GetFullPath(globalTemplate));
    }

    [Fact]
    public void Queue_request_uses_built_in_template_when_system_template_is_blank()
    {
        using var fixture = new ProofTemplateFixture();
        var account = new TikTokAccountProfile
        {
            TiktokProofTemplateDocxPath = fixture.CreateTemplate(),
            TiktokProofAccountConfigMigrated = true,
        };

        var request = TikTokProofMaterialService.CreateQueueRequest(
            new QueueProjectItem { NewTitle = "内置模板" }, new ClientSettings(), account,
            fixture.DirectoryPath, new DateOnly(2026, 11, 10));

        Path.GetFileName(request.TemplateDocxPath).Should().Be(TikTokProofMaterialTemplateProvider.BuiltInTemplateFileName);
    }

    private static TikTokProofMaterialRequest CreateRequest(string templatePath, string outputPath) =>
        new(
            templatePath,
            outputPath,
            TikTokProofMaterialDocumentBuilder.LegacyTemplateCopyrightCompanyName,
            TikTokProofMaterialDocumentBuilder.LegacyTemplateDeclarantCompanyName,
            "新剧名",
            new DateOnly(2026, 7, 14));

    private static DocumentSnapshot ReadDocumentSnapshot(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var mainPart = document.MainDocumentPart!;
        var body = mainPart.Document.Body!;
        var text = string.Concat(body.Descendants<W.Text>().Select(node => node.Text));
        var anchor = body.Descendants<DW.Anchor>().Single();
        var anchorXml = anchor.OuterXml;
        var anchorWithoutRotation = (DW.Anchor)anchor.CloneNode(true);
        foreach (var transform in anchorWithoutRotation.Descendants<A.Transform2D>())
        {
            transform.Rotation = null;
        }

        var imagePart = mainPart.ImageParts.Single();
        using var imageStream = imagePart.GetStream(FileMode.Open, FileAccess.Read);
        using var imageBuffer = new MemoryStream();
        imageStream.CopyTo(imageBuffer);
        return new DocumentSnapshot(
            text,
            anchorXml,
            imageBuffer.ToArray(),
            body.Descendants<W.Bold>().Count(),
            imagePart.ContentType,
            body.Descendants<A.Transform2D>().Single().Rotation?.Value,
            anchorWithoutRotation.OuterXml);
    }

    private static byte[] CreateTransparentSealBytes()
    {
        using var image = new Image<Rgba32>(32, 32, new Rgba32(0, 0, 0, 0));
        image.ProcessPixelRows(accessor =>
        {
            for (var y = 8; y < 24; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 8; x < 24; x++)
                {
                    row[x] = new Rgba32(220, 20, 30, 255);
                }
            }
        });
        using var output = new MemoryStream();
        image.SaveAsPng(output);
        return output.ToArray();
    }

    private sealed record DocumentSnapshot(
        string Text,
        string AnchorXml,
        byte[] ImageBytes,
        int BoldCount,
        string ImageContentType,
        int? SealRotation,
        string AnchorXmlWithoutRotation);

    private sealed class StubRenderer(
        string name,
        Func<string, string, CancellationToken, Task> render) : ITikTokProofMaterialPdfRenderer
    {
        public string Name { get; } = name;

        public Task RenderAsync(
            string docxPath,
            string outputPdfPath,
            TikTokProofMaterialPdfRenderOptions options,
            CancellationToken cancellationToken) =>
            render(docxPath, outputPdfPath, cancellationToken);
    }

    private sealed class StubWpsProofMaterialAutomation(
        Action<string, string, string?, CancellationToken> export) : IWpsProofMaterialAutomation
    {
        public void ExportToPdf(
            string docxPath,
            string outputPdfPath,
            string? wpsExecutablePath,
            CancellationToken cancellationToken) =>
            export(docxPath, outputPdfPath, wpsExecutablePath, cancellationToken);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class ProofTemplateFixture : IDisposable
    {
        public ProofTemplateFixture()
        {
            DirectoryPath = Path.Combine(Path.GetTempPath(), $"proof-material-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(DirectoryPath);
        }

        public string DirectoryPath { get; }

        public string CreateTemplate(
            bool includeDramaTitle = true,
            int? sealRotation = null,
            int? sealCrop = null)
        {
            var path = Path.Combine(DirectoryPath, $"template-{Guid.NewGuid():N}.docx");
            using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
            var mainPart = document.AddMainDocumentPart();
            mainPart.Document = new W.Document(new W.Body());
            var imagePart = mainPart.AddImagePart(ImagePartType.Png);
            using (var stream = new MemoryStream(TemplateSealBytes, writable: false))
            {
                imagePart.FeedData(stream);
            }

            var imageRelationshipId = mainPart.GetIdOfPart(imagePart);
            var body = mainPart.Document.Body!;
            body.Append(
                new W.Paragraph(
                    new W.Run(
                        new W.RunProperties(new W.Bold()),
                        new W.Text("致【武汉")),
                    new W.Run(new W.Text("星漫光年科技有限公司】（下称 “贵方”）"))),
                new W.Paragraph(
                    new W.Run(new W.Text("本公司【武汉速")),
                    new W.Run(new W.Text("视科技有限公司】与贵方完整签署协议，剧名暂定【")),
                    new W.Run(new W.Text(includeDramaTitle ? "创业路上" : "不存在的")),
                    new W.Run(new W.Text(includeDramaTitle ? "闺蜜反目维权】。" : "模板标题】。"))),
                new W.Paragraph(
                    new W.Run(new W.Text("声明人：【武汉速视科技有限公司】 ")),
                    new W.Run(CreateFloatingSeal(imageRelationshipId, sealRotation, sealCrop))),
                new W.Paragraph(
                    new W.Run(new W.Text("2026")),
                    new W.Run(new W.Text("年【")),
                    new W.Run(new W.Text("7")),
                    new W.Run(new W.Text("】月【")),
                    new W.Run(new W.Text("13")),
                    new W.Run(new W.Text("】日"))));
            mainPart.Document.Save();
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch
            {
            }
        }

        private static W.Drawing CreateFloatingSeal(
            string relationshipId,
            int? sealRotation,
            int? sealCrop)
        {
            const long width = 1_800_000L;
            const long height = 1_800_000L;
            var transform = new A.Transform2D(
                new A.Offset { X = 0L, Y = 0L },
                new A.Extents { Cx = width, Cy = height });
            if (sealRotation is not null)
            {
                transform.Rotation = sealRotation.Value;
            }

            var blipFill = new PIC.BlipFill(new A.Blip { Embed = relationshipId });
            if (sealCrop is not null)
            {
                blipFill.Append(new A.SourceRectangle
                {
                    Top = sealCrop.Value,
                    Bottom = sealCrop.Value,
                });
            }
            blipFill.Append(new A.Stretch(new A.FillRectangle()));

            var picture = new PIC.Picture(
                new PIC.NonVisualPictureProperties(
                    new PIC.NonVisualDrawingProperties { Id = 1U, Name = "template-seal.png" },
                    new PIC.NonVisualPictureDrawingProperties()),
                blipFill,
                new PIC.ShapeProperties(
                    transform,
                    new A.PresetGeometry(new A.AdjustValueList())
                    {
                        Preset = A.ShapeTypeValues.Rectangle,
                    }));
            var graphic = new A.Graphic(
                new A.GraphicData(picture)
                {
                    Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture",
                });
            var anchor = new DW.Anchor(
                new DW.SimplePosition { X = 0L, Y = 0L },
                new DW.HorizontalPosition(new DW.PositionOffset("0"))
                {
                    RelativeFrom = DW.HorizontalRelativePositionValues.Column,
                },
                new DW.VerticalPosition(new DW.PositionOffset("0"))
                {
                    RelativeFrom = DW.VerticalRelativePositionValues.Paragraph,
                },
                new DW.Extent { Cx = width, Cy = height },
                new DW.EffectExtent
                {
                    LeftEdge = 0L,
                    TopEdge = 0L,
                    RightEdge = 0L,
                    BottomEdge = 0L,
                },
                new DW.WrapNone(),
                new DW.DocProperties { Id = 1U, Name = "template-seal.png" },
                new DW.NonVisualGraphicFrameDrawingProperties(
                    new A.GraphicFrameLocks { NoChangeAspect = true }),
                graphic)
            {
                DistanceFromTop = 0U,
                DistanceFromBottom = 0U,
                DistanceFromLeft = 0U,
                DistanceFromRight = 0U,
                SimplePos = false,
                RelativeHeight = 251_658_240U,
                BehindDoc = false,
                Locked = false,
                LayoutInCell = true,
                AllowOverlap = true,
            };
            return new W.Drawing(anchor);
        }
    }
}
