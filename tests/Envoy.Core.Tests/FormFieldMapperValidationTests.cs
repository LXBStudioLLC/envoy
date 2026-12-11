using Envoy.Core.Models;
using Envoy.Core.Services;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// APP-09: the field mapper's validation is the invention firewall. Plans are
/// strict offline artifacts (no model, no network); UIWhoever produces them
/// must obey the structural whitelist.
/// </summary>
public sealed class FormFieldMapperValidationTests
{
    private static FormFieldInfo Text(int i, string label = "Email Address", string type = "email") =>
        new(i, type, label, "#envoy-field-" + i, false, Array.Empty<string>(), "");
    private static FormFieldInfo Select(int i, string label, params string[] options) =>
        new(i, "select", label, "#envoy-field-" + i, false, options, "");
    private static FormFieldMapper.RawPlanItem Plan(int i, string? action, string? value) =>
        new(i, action, value, null);

    /// <summary>An offered-slot list for validation; count-based like the old bankCount. Text slots by default; toggle tests assert the pf: grammar. Slots bind to a field index the way MapAsync builds them.</summary>
    private static IReadOnlyList<FormFieldMapper.SlotCandidate> Offered(int count, int boundField = 0) =>
        Enumerable.Range(0, count).Select(n => new FormFieldMapper.SlotCandidate(
            n,
            n, // BankId is positional here (id-space slot)
            new AnswerBankEntry(Guid.NewGuid(), $"Stored question {n}", "Yes", DateTime.UtcNow, DateTime.UtcNow),
            $"Live label {n}",
            $"Stored answer {n}", // text for fill plans
            null,                // toggles are exercised with pf: grammar in this suite
            boundField)).ToList(); // the field the slot was matched for (MapAsync always binds)

    [Fact]
    public void GoodFillPlan_WithKnownKey_Passes()
    {
        var fields = new[] { Text(0), Text(1, "First Name", "text") };
        var raw = new[] { Plan(0, "fill", "pf:email"), Plan(1, "fill", "pf:first_name") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        Assert.All(plans, p => Assert.NotEqual(FieldPlanAction.NeedsHuman, p.Action));
        Assert.Equal(2, plans.Count(p => p.Action == FieldPlanAction.Fill));
    }

    [Fact]
    public void InventedValue_IsRefused()
    {
        var fields = new[] { Text(0) };
        var raw = new[] { Plan(0, "fill", "I am a great fit!") }; // free text = invention

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        var p = Assert.Single(plans);
        Assert.Equal(FieldPlanAction.NeedsHuman, p.Action);
        Assert.Equal("invented value refused", p.Note);
    }

    [Fact]
    public void UnknownProfileKey_IsRefused()
    {
        var fields = new[] { Text(0) };
        var raw = new[] { Plan(0, "fill", "pf:hacked_key_that_doesnt_exist") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        Assert.Equal(FieldPlanAction.NeedsHuman, Assert.Single(plans).Action);
    }

    [Fact]
    public void Select_ViaBankSlotBoundToTheField_Passes()
    {
        var fields = new[] { Select(0, "Years of experience", "0-1", "1-3", "4+") };
        var slots = new List<FormFieldMapper.SlotCandidate>
        {
            new(0, 0, new AnswerBankEntry(Guid.NewGuid(), "Years of experience", "4+", DateTime.UtcNow, DateTime.UtcNow),
                "Years of experience", "4+", null, FieldIndex: 0)
        };
        var raw = new[] { Plan(0, "select", "#0") };

        var plans = FormFieldMapper.Validate(fields, raw, slots);

        Assert.Equal(FieldPlanAction.Select, Assert.Single(plans).Action);
        Assert.Equal("#0", Assert.Single(plans).ValueSource);
    }

    [Fact]
    public void Select_ViaProfileKey_Passes()
    {
        var fields = new[] { Select(0, "Years of experience", "0-1", "1-3", "4+") };
        var raw = new[] { Plan(0, "select", "pf:years_experience") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        Assert.Equal(FieldPlanAction.Select, Assert.Single(plans).Action);
    }

    [Fact]
    public void Select_RawOptionText_IsRefused()
    {
        // Audit fix pin: the loophole that let the model answer knockout
        // questions with any option string it liked ("salary → $1", "will you
        // need sponsorship → No") is closed structurally.
        var fields = new[] { Select(0, "Will you now or in the future require sponsorship?", "Yes", "No") };
        var raw = new[] { Plan(0, "select", "No") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        var p = Assert.Single(plans);
        Assert.Equal(FieldPlanAction.NeedsHuman, p.Action);
        Assert.Contains("never invented option text", p.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Select_BankSlotBoundToAnotherField_IsRefused()
    {
        // Audit fix pin: slots only address the field they were matched for —
        // a sponsorship-question slot can never click an authorization select.
        var fields = new[] { Select(0, "Are you authorized to work in the US?", "Yes", "No") };
        var slots = new List<FormFieldMapper.SlotCandidate>
        {
            new(0, 0, new AnswerBankEntry(Guid.NewGuid(), "Do you require visa sponsorship?", "No", DateTime.UtcNow, DateTime.UtcNow),
                "Do you require visa sponsorship?", "No", null, FieldIndex: 1) // built for field 1
        };
        var raw = new[] { Plan(0, "select", "#0") };

        var plans = FormFieldMapper.Validate(fields, raw, slots);

        Assert.Equal(FieldPlanAction.NeedsHuman, Assert.Single(plans).Action);
    }

    [Fact]
    public void Toggle_MustBeBool()
    {
        var fields = new[] { new FormFieldInfo(0, "checkbox", "Over 18", "#c18", false, Array.Empty<string>(), "") };
        var raw = new[] { Plan(0, "toggle", "pf:yes_please") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        Assert.Equal(FieldPlanAction.NeedsHuman, Assert.Single(plans).Action);
    }

    [Fact]
    public void Toggle_Bool_Passes()
    {
        var fields = new[] { new FormFieldInfo(0, "checkbox", "Over 18", "#c18", false, Array.Empty<string>(), "") };
        var raw = new[] { Plan(0, "toggle", "pf:true") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        Assert.Equal(FieldPlanAction.Toggle, Assert.Single(plans).Action);
    }

    [Fact]
    public void BankCandidate_WithinRange_Passes()
    {
        var fields = new[] { Text(0, "Tell us about yourself", "textarea") };
        var raw = new[] { Plan(0, "fill", "#0") }; // the one candidate the prompt offered

        var plans = FormFieldMapper.Validate(fields, raw, Offered(1));

        Assert.Equal(FieldPlanAction.Fill, Assert.Single(plans).Action);
    }

    [Fact]
    public void BankCandidate_OutOfRange_IsRefused()
    {
        var fields = new[] { Text(0, "Tell us about yourself", "textarea") };
        var raw = new[] { Plan(0, "fill", "#7") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(1));

        Assert.Equal(FieldPlanAction.NeedsHuman, Assert.Single(plans).Action);
    }

    [Fact]
    public void UnmappedFields_DefaultToNeedsHuman()
    {
        var fields = new[] { Text(0), Text(1, "Zip Code", "text") };
        var raw = new[] { Plan(0, "fill", "pf:email") };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        var unmapped = plans.Single(p => p.Index == 1);
        Assert.Equal(FieldPlanAction.NeedsHuman, unmapped.Action);
        Assert.Equal("unmapped", unmapped.Note);
    }

    [Fact]
    public void DuplicatePlans_FirstWins()
    {
        var fields = new[] { Text(0) };
        var raw = new[]
        {
            Plan(0, "fill", "pf:email"),
            Plan(0, "fill", "pf:first_name") // second plan for the same field: ignored
        };

        var plans = FormFieldMapper.Validate(fields, raw, Offered(0));

        var p = Assert.Single(plans.Where(x => x.Index == 0));
        Assert.Equal("pf:email", p.ValueSource);
    }

    /// <summary>The no-evidence firewall from the prompt, verifiable in tests: no EEO/salary keys may leak in the catalog.</summary>
    [Fact]
    public void EeoAndSalary_CannotComeFromProfileCatalog()
    {
        var catalogKeys = FormFieldPrompts.Catalog.Select(c => c.Key).ToList();

        Assert.DoesNotContain(catalogKeys, k => k.Contains("salary"));
        Assert.DoesNotContain(catalogKeys, k => k.Contains("gender"));
        Assert.DoesNotContain(catalogKeys, k => k.Contains("race"));
        Assert.DoesNotContain(catalogKeys, k => k.Contains("veteran"));
        Assert.DoesNotContain(catalogKeys, k => k.Contains("sponsorship"));
    }

    // ── Audit fixes: question-blind truth normalization ─────────────────

    [Theory]
    [InlineData("Yes", true)]
    [InlineData("yes (US citizen)", true)]
    [InlineData("True", true)]
    [InlineData("I agree", true)]
    [InlineData("No", false)]
    [InlineData("No - not over 18", false)]
    [InlineData("declined", false)]
    public void NormalizeTruth_UnambiguousAnswers_Read(string answer, bool expected)
    {
        Assert.Equal(expected, FormFieldMapper.NormalizeTruth(answer));
    }

    [Theory]
    [InlineData("requires sponsorship")]  // polarity is unknowable without the question
    [InlineData("none")]                  // used to read as a definite No
    [InlineData("not sure")]
    [InlineData("not applicable")]
    [InlineData("I am passionate about shipping quality software.")]
    public void NormalizeTruth_AmbiguousOrProse_NeverClicks(string answer)
    {
        Assert.Null(FormFieldMapper.NormalizeTruth(answer));
    }

    // ── Audit fixes: slot-field binding ─────────────────────────────────

    [Fact]
    public void BankSlot_MatchedForAnotherField_IsRefusedForThisOne()
    {
        // The stored answer belongs to field 1's question; field 0 may never
        // borrow it (a sponsorship slot can't answer an authorization box).
        var fields = new[] { Text(0, "Tell us about yourself", "textarea"), Text(1, "Why this role?", "textarea") };
        var raw = new[] { Plan(0, "fill", "#0") };
        var slots = Offered(1, boundField: 1);

        var plans = FormFieldMapper.Validate(fields, raw, slots);

        var p = Assert.Single(plans.Where(x => x.Index == 0));
        Assert.Equal(FieldPlanAction.NeedsHuman, p.Action);
    }
}
