using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class MultipartFormParserTests
{
    private const string Boundary = "----ZnakScanBoundary42";

    private static byte[] Body(params (string Headers, string Content)[] parts)
    {
        var sb = new StringBuilder();
        foreach (var (headers, content) in parts)
        {
            sb.Append("--").Append(Boundary).Append("\r\n");
            sb.Append(headers).Append("\r\n\r\n");
            sb.Append(content).Append("\r\n");
        }
        sb.Append("--").Append(Boundary).Append("--\r\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    [Fact]
    public void Parse_FieldsAndFile()
    {
        var body = Body(
            ("Content-Disposition: form-data; name=\"task\"", "task-001.csv"),
            ("Content-Disposition: form-data; name=\"summary\"", "3 кода"),
            ("Content-Disposition: form-data; name=\"file\"; filename=\"result.csv\"\r\nContent-Type: text/csv",
                "code,value\r\n123,ok\r\n"));

        var form = MultipartFormParser.Parse(body, Boundary, maxFileBytes: 1024 * 1024);

        Assert.Equal("task-001.csv", form.Fields["task"]);
        Assert.Equal("3 кода", form.Fields["summary"]);
        var file = Assert.Single(form.Files);
        Assert.Equal("file", file.Name);
        Assert.Equal("result.csv", file.FileName);
        Assert.Equal("text/csv", file.ContentType);
        Assert.Equal("code,value\r\n123,ok\r\n", Encoding.UTF8.GetString(file.Data));
    }

    [Fact]
    public void Parse_Utf8Filename_AndRfc5987()
    {
        var body = Body(
            ("Content-Disposition: form-data; name=\"file\"; filename=\"итог.csv\"", "a,b\r\n"),
            ("Content-Disposition: form-data; name=\"file2\"; filename*=UTF-8''%D0%B8%D1%82%D0%BE%D0%B3.json",
                "{}"));

        var form = MultipartFormParser.Parse(body, Boundary, 1024 * 1024);

        Assert.Equal(2, form.Files.Count);
        Assert.Equal("итог.csv", form.Files[0].FileName);
        Assert.Equal("итог.json", form.Files[1].FileName);
    }

    [Fact]
    public void Parse_ContentContainingBoundaryLikeText_IsNotSplit()
    {
        const string content = "first\r\n--" + Boundary + "-not-a-boundary\r\nlast";
        var body = Body(
            ("Content-Disposition: form-data; name=\"file\"; filename=\"a.csv\"", content));

        var form = MultipartFormParser.Parse(body, Boundary, 1024 * 1024);

        Assert.Equal(content, Encoding.UTF8.GetString(Assert.Single(form.Files).Data));
    }

    [Fact]
    public void Parse_QuotedBoundary_AndEscapedFilename()
    {
        var contentType = "multipart/form-data; boundary=\"" + Boundary + "\"; charset=utf-8";
        Assert.Equal(Boundary, MultipartFormParser.GetBoundary(contentType));

        var body = Body(("Content-Disposition: form-data; name=\"file\"; filename=\"a\\\"b.csv\"", "x"));
        var form = MultipartFormParser.Parse(body, Boundary, 1024);
        Assert.Equal("a\"b.csv", Assert.Single(form.Files).FileName);
    }

    [Fact]
    public void Parse_MissingClosingBoundary_Throws()
    {
        var body = Encoding.UTF8.GetBytes(
            $"--{Boundary}\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nvalue\r\n");

        Assert.Throws<MultipartFormatException>(() =>
            MultipartFormParser.Parse(body, Boundary, 1024));
    }

    [Fact]
    public void Parse_EmptyBody_Throws()
    {
        Assert.Throws<MultipartFormatException>(() =>
            MultipartFormParser.Parse(Array.Empty<byte>(), Boundary, 1024));
    }

    [Fact]
    public void Parse_FileTooLarge_ThrowsLimit()
    {
        var body = Body(
            ("Content-Disposition: form-data; name=\"file\"; filename=\"a.csv\"", new string('x', 100)));

        Assert.Throws<MultipartLimitException>(() =>
            MultipartFormParser.Parse(body, Boundary, maxFileBytes: 20));
    }

    [Fact]
    public void Parse_FieldTooLarge_ThrowsLimit()
    {
        var body = Body(
            ("Content-Disposition: form-data; name=\"summary\"", new string('x', 100)));

        Assert.Throws<MultipartLimitException>(() =>
            MultipartFormParser.Parse(body, Boundary, 1024, maxFieldBytes: 10));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("application/json")]
    [InlineData("multipart/form-data")]
    public void GetBoundary_RejectsBadContentType(string? contentType)
    {
        Assert.Throws<MultipartFormatException>(() => MultipartFormParser.GetBoundary(contentType));
    }

    [Fact]
    public async Task ReadBody_EnforcesLimit()
    {
        var data = new byte[5000];
        using var stream = new MemoryStream(data);

        await Assert.ThrowsAsync<MultipartLimitException>(() =>
            MultipartFormParser.ReadBodyAsync(stream, 5000, 1000));

        using var stream2 = new MemoryStream(data);
        var body = await MultipartFormParser.ReadBodyAsync(stream2, null, 10_000);
        Assert.Equal(data.Length, body.Length);
    }

    [Fact]
    public void Parse_MultipleFilesAndOrder()
    {
        var body = Body(
            ("Content-Disposition: form-data; name=\"a\"; filename=\"a.csv\"", "1"),
            ("Content-Disposition: form-data; name=\"b\"; filename=\"b.json\"", "2"));

        var form = MultipartFormParser.Parse(body, Boundary, 1024);
        Assert.Equal(new[] { "a", "b" }, form.Files.Select(f => f.Name).ToArray());
    }
}
