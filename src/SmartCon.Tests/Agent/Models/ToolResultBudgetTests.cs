using System.Text.Json;
using Xunit;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Tests.Agent.Models;

public sealed class ToolResultBudgetTests
{
    [Fact]
    public void Serialize_SmallResult_IsUntouched()
    {
        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { total = 1, elements = new[] { new { elementId = 1 } } }),
            "ok");

        var json = ToolResultBudget.Serialize(result);

        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        Assert.False(document.RootElement.GetProperty("data").TryGetProperty("truncated", out _));
    }

    [Fact]
    public void Serialize_LargeArray_IsTrimmedStructurally()
    {
        var elements = Enumerable.Range(0, 1000)
            .Select(index => new
            {
                elementId = index,
                name = "Wall number " + index + " with a reasonably long descriptive name",
                category = "OST_Walls",
                level = "Level 1"
            })
            .ToArray();

        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { total = elements.Length, elements }),
            "big");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 5000);

        Assert.True(json.Length <= 5000, "trimmed json must fit the budget, was " + json.Length);

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.True(data.GetProperty("elementsTotal").GetInt32() >= 1000);
        Assert.True(data.GetProperty("elementsReturned").GetInt32() < 1000);
        Assert.Equal(
            data.GetProperty("elements").GetArrayLength(),
            data.GetProperty("elementsReturned").GetInt32());
        Assert.False(string.IsNullOrEmpty(data.GetProperty("hint").GetString()));
    }

    [Fact]
    public void Serialize_OverBudgetFamilies_KeepsTotalAndNeverEmptiesTheArray()
    {
        // Stress-test #3: families=[] next to familiesTotal=5 read as "nothing found".
        var families = Enumerable.Range(0, 5)
            .Select(index => new
            {
                familyId = index,
                familyName = "F" + index,
                matchedTypes = Enumerable.Range(0, 120)
                    .Select(type => new { typeId = type, value = new string('x', 60) })
                    .ToArray()
            })
            .ToArray();

        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new
            {
                families,
                familiesTotal = families.Length
            }),
            "found 5 families");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 4000);

        Assert.True(json.Length <= 4000);
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.Equal(5, data.GetProperty("familiesTotal").GetInt32());

        if (data.TryGetProperty("families", out var array))
        {
            Assert.True(
                array.GetArrayLength() > 0,
                "a truncated array must never be emptied while its total is still reported");
        }
    }

    [Fact]
    public void Serialize_NoArrays_FallsBackToDigest()
    {
        var payload = new { total = 5, padding = new string('x', 20000) };
        var result = ToolResult.Ok(JsonSerializer.SerializeToElement(payload), "huge");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 2000);

        Assert.True(json.Length <= 2000);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("data").GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Serialize_KeepsSuccessAndMessage()
    {
        var elements = Enumerable.Range(0, 500).Select(i => new { id = i }).ToArray();
        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { elements }),
            "Processed 500 items");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 1000);

        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        var message = document.RootElement.GetProperty("message").GetString();
        Assert.StartsWith("Processed 500 items", message);
        Assert.Contains("[truncated:", message);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.True(data.GetProperty("elementsReturned").GetInt32() < 500);
    }

    [Fact]
    public void Trim_NonJsonInput_IsReturnedAsIs()
    {
        Assert.Equal("not json", ToolResultBudget.Trim("not json", 10));
    }

    [Fact]
    public void Serialize_TrimmedResult_CarriesTheHandleAndBlobHint()
    {
        var views = Enumerable.Range(0, 300)
            .Select(i => new { id = i, name = "План " + i })
            .ToArray();
        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { views }),
            "ok");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 2000, resultHandle: "call_1");

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.Equal("call_1", data.GetProperty("resultHandle").GetString());
        Assert.Contains("read_tool_result", data.GetProperty("hint").GetString());
    }

    [Fact]
    public void SerializeFull_IsNotTrimmed()
    {
        var items = Enumerable.Range(0, 5000)
            .Select(i => new { id = i })
            .ToArray();
        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { items }),
            "ok");

        var full = ToolResultBudget.SerializeFull(result);

        Assert.True(full.Length > ToolResultBudget.DefaultMaxCharacters);
        Assert.DoesNotContain("truncated", full, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_FailureResult_KeepsErrorCode()
    {
        var items = Enumerable.Range(0, 300)
            .Select(i => new { id = i, reason = "duplicate name" })
            .ToArray();
        var result = ToolResult.Fail(
            "all_items_failed",
            "Nothing was renamed",
            data: JsonSerializer.SerializeToElement(new { failed = items }));

        var json = ToolResultBudget.Serialize(result, maxCharacters: 1000);

        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("all_items_failed", document.RootElement.GetProperty("errorCode").GetString());
        Assert.True(document.RootElement.GetProperty("data").GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Serialize_LargeFamilyList_TrimsFamiliesArrayHonestly()
    {
        var families = Enumerable.Range(0, 1000)
            .Select(index => new
            {
                familyId = index + 1,
                name = "KR_SHAR_VOLK_" + index + "_with_a_long_descriptive_name",
                category = "OST_PipeAccessory",
                typeCount = 12
            })
            .ToArray();

        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new
            {
                total = families.Length,
                returned = families.Length,
                families
            }),
            "big");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 5000);

        Assert.True(json.Length <= 5000, "trimmed json must fit the budget, was " + json.Length);

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.True(data.GetProperty("familiesTotal").GetInt32() >= 1000);
        var returned = data.GetProperty("familiesReturned").GetInt32();
        Assert.True(returned < 1000);
        // "returned" is the page size of families[], not the pre-trim count:
        // returned=173 next to familiesReturned=43 is a contradictory answer.
        Assert.Equal(returned, data.GetProperty("returned").GetInt32());
    }

    [Fact]
    public void MaxCharactersFor_LoadToolPackGetsTheExpandedBudget()
    {
        // Pack skills are sent once per conversation: trimming them away would lose
        // the manual for the whole chat, so the pack loader gets a larger budget.
        Assert.Equal(
            ToolResultBudget.MetaMaxCharacters,
            ToolResultBudget.MaxCharactersFor("load_tool_pack"));
        Assert.Equal(
            ToolResultBudget.DefaultMaxCharacters,
            ToolResultBudget.MaxCharactersFor("list_views"));
        Assert.Equal(
            ToolResultBudget.DefaultMaxCharacters,
            ToolResultBudget.MaxCharactersFor(null));
    }

    [Fact]
    public void Serialize_OverBudget_DigestKeepsPackSkills()
    {
        // A pack skill is sent once per conversation: losing the text to the budget
        // while SentPackSkills already marked it sent would drop the manual forever.
        var cards = Enumerable.Range(0, 200)
            .Select(index => new { name = "tool_" + index, purpose = new string('x', 40) })
            .ToArray();
        var markdown = "## Пак filters\n" + new string('y', 200);
        var skills = new[] { new { pack = "filters", markdown } };

        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { cards, skills }),
            "big");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 2000);

        Assert.True(json.Length <= 2000, "trimmed json must fit the budget, was " + json.Length);

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("truncated").GetBoolean());
        var returned = data.GetProperty("skills").EnumerateArray().Single();
        Assert.Equal("filters", returned.GetProperty("pack").GetString());
        Assert.Equal(markdown, returned.GetProperty("markdown").GetString());
    }

    [Fact]
    public void Serialize_OverBudget_DigestKeepsScheduleComposition()
    {
        // S.45: a paged schedule read that turns into a digest must still say
        // what the set holds, or the model pages one row at a time.
        var rows = Enumerable.Range(0, 300)
            .Select(index => new
            {
                elementId = 100000 + index,
                kind = "instance",
                typeId = 200000 + index % 55,
                typeName = "type_" + index % 55,
                category = index % 3 == 0 ? "Трубы" : "Оборудование"
            })
            .ToArray();
        var byCategory = new[]
        {
            new { category = "Оборудование", count = 200 },
            new { category = "Трубы", count = 100 }
        };

        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new
            {
                total = 300,
                returned = 300,
                offset = 0,
                byCategory,
                uniqueTypes = 55,
                sampleTypeNames = new[] { "type_1", "type_2" },
                note = "composition summary survives the digest",
                rows
            }),
            "big");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 3000);

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, data.GetProperty("byCategory").GetArrayLength());
        Assert.Equal(55, data.GetProperty("uniqueTypes").GetInt32());
        Assert.Equal("type_1", data.GetProperty("sampleTypeNames")[0].GetString());
        Assert.Equal(
            "composition summary survives the digest",
            data.GetProperty("note").GetString());
    }

    [Fact]
    public void Serialize_OverBudget_SchemasYieldBeforeSkills()
    {
        var schemas = Enumerable.Range(0, 8)
            .Select(index => new { name = "tool_" + index, inputSchema = new string('s', 500) })
            .ToArray();
        var markdown = "## Пак filters\n" + new string('y', 600);
        var skills = new[] { new { pack = "filters", markdown } };

        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { schemas, skills }),
            "big");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 3000);

        Assert.True(json.Length <= 3000, "trimmed json must fit the budget, was " + json.Length);

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.Equal(8, data.GetProperty("schemasTotal").GetInt32());
        Assert.True(data.GetProperty("schemasReturned").GetInt32() < 8);
        Assert.Equal(markdown, data.GetProperty("skills")[0].GetProperty("markdown").GetString());
    }

    [Fact]
    public void InjectResultHandle_UntrimmedResult_CarriesTheHandleInData()
    {
        // AlwaysStoreResult tools: even a result that fits the budget exposes
        // resultHandle, so a $result reference works for every call (S.47, #532).
        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { setParameters = new { items = new[] { 1, 2 } } }),
            "ok");

        var full = ToolResultBudget.SerializeFull(result);
        var json = ToolResultBudget.InjectResultHandle(full, "call_7");

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        Assert.Equal("call_7", data.GetProperty("resultHandle").GetString());
        Assert.Equal(2, data.GetProperty("setParameters").GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void InjectResultHandle_NotAnObjectData_ReturnsJsonUnchanged()
    {
        var json = "[1,2,3]";

        Assert.Equal(json, ToolResultBudget.InjectResultHandle(json, "call_7"));
    }

    /// <summary>После нескольких делений массива пополам message должен содержать финальный счётчик returned, а не значение 1-й итерации.</summary>
    [Fact]
    public void Serialize_MultiHalving_UpdatesMessageCountToFinalReturned()
    {
        var parameters = Enumerable.Range(0, 64)
            .Select(i => new { name = "Param_" + i, payload = new string('p', 120) })
            .ToArray();
        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new { total = 64, returned = 64, parameters }),
            "Read 64 of 64");

        var json = ToolResultBudget.Serialize(result, maxCharacters: 2500, resultHandle: "call_1");

        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        var actualReturned = data.GetProperty("parametersReturned").GetInt32();
        Assert.True(actualReturned < 32, "expected more than one halving, got " + actualReturned);
        var message = doc.RootElement.GetProperty("message").GetString()!;
        Assert.Contains("[truncated: " + actualReturned + " of 64 parameters returned", message, StringComparison.Ordinal);
    }

    /// <summary>Огромный корневой массив warnings не должен выбивать minimal-конверт и стирать hasMore/nextOffset.</summary>
    [Fact]
    public void Serialize_HugeRootWarnings_PreservesHasMoreAndNextOffset()
    {
        var warnings = Enumerable.Range(0, 120)
            .Select(i => "Element " + i + ": No parameter with GUID 11c1d256-baa8-490d-86b8-16414179335b found on element.")
            .ToArray();
        var result = ToolResult.Ok(
            JsonSerializer.SerializeToElement(new
            {
                offset = 0,
                hasMore = true,
                nextOffset = 500,
                total = 500,
                returned = 500,
                skipped = new[] { new { id = 1, reason = "empty" } }
            }),
            "25 change(s) applied, 475 skipped, 0 failed.",
            affectedCount: 25,
            warnings: warnings);

        var json = ToolResultBudget.Serialize(result, maxCharacters: 3000, resultHandle: "call_w");

        Assert.True(json.Length <= 3000, "trimmed json must fit budget, was " + json.Length);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("hasMore").GetBoolean());
        Assert.Equal(500, data.GetProperty("nextOffset").GetInt32());
        Assert.Equal(120, data.GetProperty("warningsTotal").GetInt32());
    }
}
