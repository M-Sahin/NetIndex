namespace NetIndex.Ingestion.Mail.Tests;

public class HtmlReductionTests
{
    [Theory]
    [InlineData("a<script>alert(1)</script>b", "ab")]
    [InlineData("a<style>p{color:red}</style>b", "ab")]
    [InlineData("<head><title>t</title><meta x></head><body>b</body>", "b")]
    [InlineData("<head><title>t</title><p>b", "b")]
    [InlineData("a<!-- comment --><!--[if mso]>office<![endif]-->b", "ab")]
    [InlineData("a<img src=\"http://127.0.0.1/x.png\" alt=\"pixel\">b", "ab")]
    [InlineData("a<template>t</template><iframe>f</iframe>b", "ab")]
    [InlineData("a<p style='d\\69splay:none'>x</p><p style='display:n\\6f ne'>x</p><p style='visibility:\\hidden'>x</p>b", "ab")]
    [InlineData("a<p style='content:\\\";display:none'>x</p>b", "ab")]
    [InlineData("a<dialog>x</dialog><datalist><option>x</datalist>b <dialog open>c</dialog>", "ab\nc")]
    [InlineData("<div style='display:none\\9'>seen</div><div style='display:none\\9 !important'>too</div>", "seen\ntoo")]
    [InlineData("<video><a href='https://v.test/w'>Watch</a></video>", "Watch (https://v.test/w)")]
    [InlineData("a</br>b</p>c", "a\nb\n\nc")]
    [InlineData("<a href='ftp://h/x'>f</a> <a href='tel:+49123'>call</a> <a href='/rel'>r</a> <a href='//h/x'>s</a>", "f (ftp://h/x) call (tel:+49123) r (/rel) s (//h/x)")]
    [InlineData("<a href='javascript:x()'>j</a> <a href='#top'>t</a> <a href=''>e</a> <a href='data:text/html,x'>d</a>", "j t e d")]
    [InlineData("shown<img alt=\"never closed", "shown")]
    public async Task Parts_that_are_not_text_are_droppedAsync(string html, string expected) => (await ReduceAsync(html)).Should().Be(expected);

    [Theory]
    [InlineData("<div style=\"display:none\">hidden</div>shown")]
    [InlineData("<div style='color:red; DISPLAY : None !important;'>hidden</div>shown")]
    [InlineData("<div style=\"display:/**/none\">hidden</div>shown")]
    [InlineData("<div style=\"display&#58;none\">hidden</div>shown")]
    [InlineData("<span style=\"visibility:hidden\">hidden</span>shown")]
    [InlineData("<p hidden>hidden</p>shown")]
    [InlineData("<div style=\"display:none\">hidden<div>hidden<p>hidden<br>hidden</div>hidden</div>shown")]
    [InlineData("<p style=\"display:none\">hidden<p>shown")]
    [InlineData("<table><tr><td hidden>hidden<td>shown</table>")]
    [InlineData("<div hidden>hidden<a href=\"http://hidden.test\">hidden</a></div>shown")]
    public async Task Hidden_text_is_dropped_and_what_follows_is_keptAsync(string html)
        => (await ReduceAsync(html)).Should().Be("shown");

    [Theory]
    [InlineData("<div style=\"display:block\">shown</div>")]
    [InlineData("<div style=\"display:none;display:block\">shown</div>")]
    [InlineData("<div style=\"background:url(display:none)\">shown</div>")]
    [InlineData("<img hidden>shown")]
    [InlineData("<br style=\"display:none\">shown")]
    [InlineData("<div data-hidden>shown</div>")]
    public async Task Visible_text_is_not_mistaken_for_hiddenAsync(string html) => (await ReduceAsync(html)).Should().Be("shown");

    [Theory]
    [InlineData("<a href=\"https://example.test/a\">the plan</a>", "the plan (https://example.test/a)")]
    [InlineData("<a href=\"https://example.test/a\">https://example.test/a</a>", "https://example.test/a")]
    [InlineData("<a href=\"https://example.test/\">example.test</a>", "example.test")]
    [InlineData("<a href=\"mailto:a@example.test\">a@example.test</a>", "a@example.test")]
    [InlineData("<a href=\"mailto:a@example.test\">Ada</a>", "Ada (a@example.test)")]
    [InlineData("<a href=\"javascript:alert(1)\">click</a>", "click")]
    [InlineData("<a href=\"#top\">up</a>", "up")]
    [InlineData("<a href=\"https://example.test/a\"><img src=x></a>end", "end")]
    [InlineData("<a href=\"https://one.test/\">one<a href=\"https://two.test/\">two", "one (https://one.test/)two (https://two.test/)")]
    public async Task Links_keep_text_and_addressAsync(string html, string expected) => (await ReduceAsync(html)).Should().Be(expected);

    [Theory]
    [InlineData("a &amp; b&nbsp;&lt;c&gt; &#8364;", "a & b <c> €")]
    [InlineData("  a \r\n  b\t c ", "a b c")]
    [InlineData("a<br>b<br/>c", "a\nb\nc")]
    [InlineData("<h1>T</h1><p>a</p><p>b</p>", "T\n\na\n\nb")]
    [InlineData("<ul><li>a</li><li>b</li></ul>", "- a\n- b")]
    [InlineData("<table><tr><th>k</th><td>v</td></tr><tr><td>1</td><td>2</td></tr></table>", "k v\n1 2")]
    [InlineData("<div>a</div><div>b</div>", "a\nb")]
    [InlineData("<pre>a\n  b</pre>c", "a\n  b\nc")]
    [InlineData("a<b>b</b>c", "abc")]
    [InlineData("<ul><li hidden>hidden<li>shown</ul>", "- shown")]
    [InlineData("a<div hidden>x</div>b", "ab")]
    [InlineData("<div hidden><table><tr><td>x</div>y</table>z</div>end", "end")]
    [InlineData("<b><div hidden></b>x</div>shown", "shown")]
    [InlineData("<span hidden><div>x</span>y</div></span>shown", "shown")]
    [InlineData("<svg><title>t</title><text>shown</text></svg>", "shown")]
    public async Task Layout_becomes_linesAsync(string html, string expected) => (await ReduceAsync(html)).Should().Be(expected);

    [Fact]
    public async Task Charset_of_the_html_itself_is_used_when_the_mail_names_noneAsync()
    {
        byte[] file = [.. "Subject: s\r\nContent-Type: text/html\r\n\r\n<meta charset=\"iso-8859-2\"><p>"u8, 0xB3, .. "</p>"u8];

        (await Load.EmlAsync(file)).Content.Should().Be("s\n\nł");
    }

    private static async Task<string> ReduceAsync(string html)
        => (await Load.EmlAsync(System.Text.Encoding.UTF8.GetBytes(Eml.Message(Eml.Html(html))), new MailLoaderOptions { IncludeSubjectInContent = false })).Content;
}
