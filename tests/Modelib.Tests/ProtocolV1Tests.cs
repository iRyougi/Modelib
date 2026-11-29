using System.Text;
using System.Text.Json;
using Modelib.Adapters;
using Modelib.Protocol;

namespace Modelib.Tests;

public sealed class ProtocolV1Tests
{
    /// <summary>hello accepts only modelib/1 with an adapter id, and refuses every hidden-information or save/branch capability.</summary>
    [Theory]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"alphadefect","obs_format":23},"capabilities":["descriptors","abort_run"]}""", "ok")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"}}""", "ok")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["visible_state"]}""", "ok")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["attach"]}""", "ok")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["advise","visible_state"]}""", "ok")]
    [InlineData("""{"op":"hello","protocol":"modelib/0","adapter":{"id":"none"}}""", "NotSupported")]
    [InlineData("""{"op":"hello","adapter":{"id":"none"}}""", "Argument")]
    [InlineData("""{"op":"hello","protocol":"modelib/1"}""", "Argument")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":""}}""", "Argument")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["privileged"]}""", "NotSupported")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["oracle"]}""", "NotSupported")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["reseed"]}""", "NotSupported")]
    [InlineData("""{"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["teleport"]}""", "NotSupported")]
    public void ParseHello_AcceptsV1AndRefusesForbiddenCapabilities(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);
        string outcome;
        try { ProtocolV1.ParseHello(doc.RootElement); outcome = "ok"; }
        catch (NotSupportedException) { outcome = "NotSupported"; }
        catch (ArgumentException) { outcome = "Argument"; }
        Assert.Equal(expected, outcome);
    }

    /// <summary>
    /// Frames split back into header and adapter bytes; a descriptor echoed by a client (keys reordered, 0.0 written as 0)
    /// matches exactly one candidate; unknown or ambiguous descriptors and moved reset fields are refused.
    /// </summary>
    [Fact]
    public void Frames_Descriptors_And_MovedResetFields()
    {
        byte[] header = Encoding.UTF8.GetBytes("""{"candidates":[]}""");
        byte[] adapterBytes = { 1, 2, 3, 255 };
        var (h, a) = ProtocolV1.SplitFrame(ProtocolV1.FramePayload(header, adapterBytes));
        Assert.Equal(header, h);
        Assert.Equal(adapterBytes, a);
        Assert.Equal(ProtocolV1.KindError, ProtocolV1.ErrorPayload("x")[0]);
        Assert.Equal(ProtocolV1.KindJson, ProtocolV1.JsonPayload(header)[0]);

        using var cands = JsonDocument.Parse("""
            [{"kind":"PlayCard","a":{"t":"card","id":"NEUTRALIZE","upgrade":0,"pile":"Hand","pos":0},"b":null,"key":null,"f":[0.0,0.0,0.0],"dup":0},
             {"kind":"PlayCard","a":{"t":"card","id":"NEUTRALIZE","upgrade":0,"pile":"Hand","pos":1},"b":null,"key":null,"f":[0.0,0.0,0.0],"dup":0},
             {"kind":"EndTurn","a":null,"b":null,"key":null,"f":[0.0,0.0,0.0],"dup":0}]
            """);
        var list = cands.RootElement.EnumerateArray().ToList();
        using var echoed = JsonDocument.Parse("""{"dup":0,"f":[0,0,0],"key":null,"b":null,"a":{"pos":1,"pile":"Hand","upgrade":0,"id":"NEUTRALIZE","t":"card"},"kind":"PlayCard"}""");
        Assert.Equal(1, ProtocolV1.MatchDescriptor(list, echoed.RootElement));

        using var unknown = JsonDocument.Parse("""{"kind":"Leave","a":null,"b":null,"key":null,"f":[0,0,0],"dup":0}""");
        Assert.Throws<ArgumentException>(() => ProtocolV1.MatchDescriptor(list, unknown.RootElement));
        Assert.Throws<ArgumentException>(() => ProtocolV1.MatchDescriptor(new[] { list[2], list[2] }, list[2]));

        using var reset = JsonDocument.Parse("""{"op":"reset","seed":"S","obs_format":23}""");
        Assert.Throws<ArgumentException>(() => ProtocolV1.RejectFieldsMovedToHello(reset.RootElement));

        using var misspelt = JsonDocument.Parse("""{"id":"alphadefect","obs_format":23,"label":true}""");
        Assert.Throws<ArgumentException>(() => ProtocolV1.RejectUnknownAdapterParams(misspelt.RootElement, "obs_format", "labels"));
        ProtocolV1.RejectUnknownAdapterParams(JsonDocument.Parse("""{"id":"x","labels":true}""").RootElement, "obs_format", "labels");
    }

    /// <summary>The vendored encoder makes formats 19-29 only (below 19 it would silently encode format 19); null = per character.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(18, false)]
    [InlineData(19, true)]
    [InlineData(23, true)]
    [InlineData(29, true)]
    [InlineData(30, false)]
    public void AlphaDefectFormats_AcceptsOnly19To29(int? format, bool accepted)
    {
        if (accepted)
            Assert.Equal(format, AlphaDefectFormats.Validate(format));
        else
            Assert.Throws<NotSupportedException>(() => AlphaDefectFormats.Validate(format));
        string level = format is int f ? AlphaDefectFormats.VerifiedLive(f) : "none";
        Assert.Equal(format is 19 or 23 ? "policy" : format is 29 ? "frames" : "none", level);

        using var mismatch = JsonDocument.Parse("""{"id":"alphadefect","no_fix113":true}""");
        Assert.Throws<NotSupportedException>(() => AlphaDefectFormats.CheckNoFix113(mismatch.RootElement, actual: false));
        AlphaDefectFormats.CheckNoFix113(mismatch.RootElement, actual: true);
    }
}
