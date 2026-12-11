using Envoy.Core.Services;
using System.Text.Json;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// APP-01 guard: the bundled site templates must ride along in EVERY build,
/// not only the installer path. `Envoy.Templates.csproj` copies its JSON to
/// output, and this project references it — so `AppContext.BaseDirectory`
/// must contain a `Templates` folder with loadable templates. If these tests
/// fail, a plain `dotnet run --project src/Envoy.UI` fails every application
/// with "No template found for this job board".
/// </summary>
public sealed class TemplateShippingTests
{
    [Fact]
    public void Templates_DirectoryShipsWithBuilds()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Templates");
        Assert.True(Directory.Exists(path), $"templates directory missing at {path}");

        var jsonFiles = Directory.EnumerateFiles(path, "*.json").ToList();
        Assert.True(jsonFiles.Count >= 5, $"expected the 5 bundled templates, found {jsonFiles.Count}");
    }

    [Fact]
    public void ShippedTemplates_LoadAndMatchTheirBoards()
    {
        var engine = new TemplateEngine(Path.Combine(AppContext.BaseDirectory, "Templates"));

        // Each bundled template file must parse and match a sample posting on its own domain.
        var cases = new (string TemplateFile, string SampleUrl)[]
        {
            ("greenhouse-default.json", "https://boards.greenhouse.io/example/jobs/123"),
            ("lever-default.json", "https://jobs.lever.co/example/123"),
            ("workday-default.json", "https://wd5.myworkdayjobs.com/example/job/123"),
            ("linkedin-easy-apply.json", "https://www.linkedin.com/jobs/view/123"),
            ("indeed-apply.json", "https://www.indeed.com/viewjob?jk=123")
        };

        foreach (var (file, url) in cases)
        {
            var template = engine.MatchTemplate(url);
            Assert.True(template is not null, $"{file} did not load or does not match its sample URL ({url})");
            Assert.True(template!.Steps.Count > 0, $"{file} loaded with zero steps");
        }
    }

    /// <summary>
    /// Audit fix pins: every shipped template's submit step must be
    /// <c>required</c> (a skipped submit must never again book a phantom
    /// "Completed") and must carry a <c>verify</c> block (verified-delivery
    /// evidence, and the only path Full-Auto host trust can accrue through).
    /// A new template without both is a regression.
    /// </summary>
    [Fact]
    public void ShippedTemplates_SubmitStepIsRequired_AndVerifyBlockPresent()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Templates");
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            var template = JsonSerializer.Deserialize<SiteTemplate>(
                File.ReadAllText(file),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            Assert.NotNull(template);

            var submits = template!.Steps.Where(s => s.Action == "conditional_click").ToList();
            Assert.True(submits.Count > 0, $"{Path.GetFileName(file)} has no submit (conditional_click) step");

            foreach (var submit in submits)
            {
                Assert.True(submit.Required,
                    $"{Path.GetFileName(file)}: submit step '{submit.Selector}' must be required");

                // require_confirmation is advisory now (the gate is code-enforced),
                // but a shipped template should still declare it. Conditional
                // mid-flow navigation must be a plain "click", never gated.
                Assert.True(submit.RequireConfirmation,
                    $"{Path.GetFileName(file)}: submit step '{submit.Selector}' should declare require_confirmation");
            }

            Assert.True(template.Verify is not null,
                $"{Path.GetFileName(file)} is missing a verify block — submissions can never count as verified and Full-Auto trust can never accrue");
            Assert.True(
                !(template.Verify!.UrlContains is null
                    && template.Verify.TextContains is null
                    && template.Verify.SelectorPresent is null),
                $"{Path.GetFileName(file)}: verify block has no condition");
        }
    }
}
