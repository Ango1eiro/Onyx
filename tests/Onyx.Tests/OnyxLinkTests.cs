using Onyx.Core;

namespace Onyx.Tests;

public class OnyxLinkTests
{
    private const string Id = "0123456789abcdef0123456789ABCDEF";

    [Theory]
    [InlineData("onyx://open/" + Id, LinkAction.Open)]
    [InlineData("onyx://rdp/" + Id, LinkAction.Rdp)]
    [InlineData("ONYX://RDP/" + Id + "/", LinkAction.Rdp)]
    [InlineData("onyx://rdp/" + Id + "?x=1#y", LinkAction.Rdp)]
    [InlineData("  onyx://open/01234567-89ab-cdef-0123-456789abcdef  ", LinkAction.Open)]
    public void ParsesUuidLinks(string raw, LinkAction action)
    {
        Assert.True(OnyxLink.TryParse(raw, out var link));
        Assert.Equal(action, link!.Action);
        Assert.NotNull(link.Target.Uuid);
        Assert.Equal(16, link.Target.Uuid!.Length);
    }

    [Fact]
    public void ParsesPathLinks()
    {
        Assert.True(OnyxLink.TryParse("onyx://rdp/%D0%9E%D0%9E%D0%9E%20%D0%A0%D0%BE%D0%BC%D0%B0%D1%88%D0%BA%D0%B0/TS", out var link));
        Assert.Null(link!.Target.Uuid);
        Assert.Equal(["ООО Ромашка", "TS"], link.Target.Path!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("vault://rdp/" + Id)]
    [InlineData("onyx://delete/" + Id)]
    [InlineData("onyx://rdp")]
    [InlineData("onyx://rdp/")]
    [InlineData("onyx://rdp/a%0Ab")]
    [InlineData("onyx://rdp/%zz")]
    [InlineData("onyx://rdp//x")]
    public void RejectsInvalidLinks(string? raw)
    {
        Assert.False(OnyxLink.TryParse(raw, out _));
    }

    [Fact]
    public void RejectsTooLongLink()
    {
        Assert.False(OnyxLink.TryParse("onyx://open/" + new string('a', 3000), out _));
    }

    [Fact]
    public void BuildRoundTrips()
    {
        var s = OnyxLink.Build(LinkAction.Rdp, Id);
        Assert.Equal("onyx://rdp/" + Id.ToLowerInvariant(), s);
        Assert.True(OnyxLink.TryParse(s, out var link));
        Assert.Equal(Id.ToUpperInvariant(), link!.Target.ToString());
    }
}
