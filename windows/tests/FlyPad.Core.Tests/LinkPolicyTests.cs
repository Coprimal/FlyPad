namespace FlyPad.Core.Tests;

public class LinkPolicyTests
{
    [Fact]
    public void WebAndMailLinksOpen()
    {
        foreach (var href in new[] { "http://example.com/a?b=1", "HTTPS://example.com", "mailto:someone@example.com" })
        {
            var open = Assert.IsType<LinkPolicy.Decision.Open>(LinkPolicy.Decide(href));
            Assert.Equal(href, open.Url.OriginalString);
        }
    }

    [Fact]
    public void FileScriptAndCustomSchemesAreRefused()
    {
        Assert.Equal(new LinkPolicy.Decision.Refuse("file"), LinkPolicy.Decide("file:///etc/passwd"));
        Assert.Equal(new LinkPolicy.Decision.Refuse("javascript"), LinkPolicy.Decide("JavaScript:alert(1)"));
        Assert.Equal(new LinkPolicy.Decision.Refuse("flypad-x"), LinkPolicy.Decide("flypad-x://open?path=/tmp"));
    }

    // The allowed fields together: cc and subject open.
    [Fact]
    public void MailLinkWithCcAndSubjectOpens()
    {
        var open = Assert.IsType<LinkPolicy.Decision.Open>(LinkPolicy.Decide("mailto:a@b.c?cc=d@e.f&subject=Hi"));
        Assert.Equal("mailto:a@b.c?cc=d@e.f&subject=Hi", open.Url.OriginalString);
    }

    // Not in the Swift tests: Foundation's URL takes the link as it is, System.Uri only in RFC 6068's equivalent form.
    [Fact]
    public void MailLinkToSeveralAddressesOpens()
    {
        var open = Assert.IsType<LinkPolicy.Decision.Open>(LinkPolicy.Decide("mailto:a@b.c,d+x@e.f?subject=Hi%20you"));
        Assert.Equal("mailto:?to=a@b.c,d%2Bx@e.f&subject=Hi%20you", open.Url.AbsoluteUri);

        // A recipient that is no address, one that would add a field, an encoded line break, a second list; the same for a
        // single recipient.
        foreach (var href in new[] { "mailto:a@b.c,", "mailto:a@b.c,d", "mailto:a@b.c,d@e.f&bcc=g@h.i",
                                     "mailto:a@b.c,d%0Ax@e.f", "mailto:a@b.c,d@e.f?to=g@h.i",
                                     "mailto:a@b.c%0Abcc=x", "mailto:a%0Abcc=x@b.c" })
            Assert.Equal(new LinkPolicy.Decision.Refuse("mailto"), LinkPolicy.Decide(href));
    }

    // A mailto link with attach is refused: its query keeps only subject, body, cc, bcc and to (keys percent-decoded), cc,
    // bcc and to hold addresses, and no address has a "%".
    [Theory]
    [InlineData("mailto:a@b.c?attach=/etc/passwd")]
    [InlineData("mailto:a@b.c?subject=Hi&Attachment=C:%5Cx.txt")]
    [InlineData("mailto:a@b.c?%61ttach=x")]
    [InlineData("mailto:a@b.c?x-unknown=1")]
    [InlineData("mailto:a@b.c,d@e.f?%74o=g@h.i")]
    [InlineData("mailto:a@b.c?bcc=x")]
    [InlineData("mailto:a@b.c?cc=d%40e.f")]
    [InlineData("mailto:a%26b@c.d")]
    [InlineData("mailto:a@b.c#?attach=x")]
    [InlineData("mailto:a@b.c?subject=x;attach=y")]
    [InlineData("mailto:a@b.c?subject=x?attach=y")]
    public void MailLinkWithOtherFieldsIsRefused(string href) =>
        Assert.Equal(new LinkPolicy.Decision.Refuse("mailto"), LinkPolicy.Decide(href));
}
