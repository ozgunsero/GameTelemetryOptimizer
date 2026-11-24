using GameOptimizer.Infrastructure.Config;

namespace GameOptimizer.Tests;

public class IniConfigDocumentTests
{
    private const string Sample =
        "; yorum satırı\r\n" +
        "[/Script/Engine.RendererSettings]\r\n" +
        "r.VSync=0\r\n" +
        "\r\n" +
        "[CrashReportClient]\r\n" +
        "bAgreeToCrashUpload=true\r\n" +
        "+Paths=../Foo\r\n" +
        "\r\n";

    [Fact]
    public void Replaces_existing_key_and_preserves_everything_else()
    {
        var doc = new IniConfigDocument(Sample, "\r\n");
        Assert.Equal("true", doc.GetValue("CrashReportClient", "bAgreeToCrashUpload"));

        doc.SetValue("CrashReportClient", "bAgreeToCrashUpload", "false");
        var result = doc.Serialize();

        Assert.Equal(Sample.Replace("bAgreeToCrashUpload=true", "bAgreeToCrashUpload=false"), result);
    }

    [Fact]
    public void Adds_missing_key_at_end_of_section_before_blank_lines()
    {
        var doc = new IniConfigDocument(Sample, "\r\n");
        doc.SetValue("crashreportclient", "bImplicitSend", "false"); // bölüm adı büyük/küçük harf duyarsız

        var lines = doc.Serialize().Split("\r\n");
        var idx = Array.IndexOf(lines, "bImplicitSend=false");
        Assert.Equal("+Paths=../Foo", lines[idx - 1]);
    }

    [Fact]
    public void Adds_missing_section_at_end()
    {
        var doc = new IniConfigDocument(Sample, "\r\n");
        doc.SetValue("Analytics", "ProviderModuleName", "");

        var text = doc.Serialize();
        Assert.Contains("[Analytics]\r\nProviderModuleName=\r\n", text);
        Assert.Equal("", doc.GetValue("Analytics", "ProviderModuleName"));
    }

    [Fact]
    public void Does_not_treat_unreal_array_operators_as_keys()
    {
        var doc = new IniConfigDocument("[S]\n+Key=1\n", "\n");
        Assert.Null(doc.GetValue("S", "Key"));
        Assert.Null(doc.GetValue("S", "+Key"));
    }

    [Fact]
    public void Global_keys_without_section_are_supported()
    {
        var doc = new IniConfigDocument("a=1\n[S]\nb=2\n", "\n");
        doc.SetValue(null, "c", "3");
        Assert.Equal("a=1\nc=3\n[S]\nb=2\n", doc.Serialize());
    }

    [Fact]
    public void KeyValue_document_supports_space_separator()
    {
        var doc = new KeyValueConfigDocument("// yorum\ncl_telemetry 1\nfps_max 240\n", "\n", " ");
        Assert.Equal("1", doc.GetValue(null, "cl_telemetry"));
        doc.SetValue(null, "cl_telemetry", "0");
        Assert.Equal("// yorum\ncl_telemetry 0\nfps_max 240\n", doc.Serialize());
    }

    [Fact]
    public void Json_document_sets_nested_path()
    {
        var doc = new JsonConfigDocument("{ \"telemetry\": { \"enabled\": true }, \"x\": 1 }");
        Assert.Equal("true", doc.GetValue(null, "telemetry.enabled"));
        doc.SetValue(null, "telemetry.enabled", "false");
        Assert.Equal("false", doc.GetValue(null, "telemetry.enabled"));
    }
}
