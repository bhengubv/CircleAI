// ChatPictureTests.cs
//
// A picture handed to the chat, when it cannot be read.
//
// The reason was put on the status line and the finally right after it wiped that line, before
// the screen was ever drawn with it: somebody chose a picture, saw "Looking at it", and then
// nothing at all.

using Bunit;
using CircleAI.Assistant;
using CircleAI.Samples.Shared.Pages;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

public class ChatPictureTests : TestContext
{
    /// <summary>A chat with one answered question in it, which is when it offers to read an image.</summary>
    private IRenderedComponent<Chat> ChatWithATurn(FakeBrain brain)
    {
        this.WireEverything();
        Services.AddSingleton<IBrain>(brain);

        var chat = RenderComponent<Chat>();
        chat.WaitForAssertion(() => Assert.NotEmpty(chat.FindAll(".empty button.suggestion")));
        chat.FindAll(".empty button.suggestion").ToList()[0].Click();
        chat.WaitForAssertion(() => Assert.NotEmpty(chat.FindAll(".probes")));
        return chat;
    }

    private static void Choose(IRenderedComponent<Chat> chat) =>
        chat.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary([1, 2, 3], "label.jpg"));

    [Fact]
    public void A_question_about_a_picture_that_fails_says_why_where_the_answer_would_be()
    {
        var chat = ChatWithATurn(new FakeBrain
        {
            MaxImageEdge = 0,
            SeeThrows = new InvalidOperationException("Nothing on this phone can see yet."),
        });

        Choose(chat);

        chat.WaitForAssertion(() => Assert.Equal(
            "Nothing on this phone can see yet.",
            chat.FindAll(".bubble.its").ToList()[^1].TextContent.Trim()));
        Assert.Empty(chat.FindAll(".typing").ToList());      // not still thinking about it
    }

    [Fact]
    public void A_picture_that_cannot_be_read_at_all_says_something()
    {
        // The test host's file cannot be resized, which stands in for one the phone cannot open:
        // it fails before there is a bubble to put the reason in.
        var chat = ChatWithATurn(new FakeBrain { MaxImageEdge = 512 });

        Choose(chat);

        chat.WaitForAssertion(() =>
            Assert.False(string.IsNullOrWhiteSpace(chat.Find(".status").TextContent)));
        Assert.DoesNotContain("Looking at it", chat.Markup, StringComparison.Ordinal);
    }
}
