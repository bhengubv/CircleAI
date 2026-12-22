// AManagerMakesACvTests.cs
//
// The CV, made on the screens a person makes it on: read the question, type the answer, press Next, to the end - with the
// interviewer the phone runs behind them, over a file of its own. What differs from a phone is the share sheet.
//
// The person is a warehouse operations manager with four years in the job. Nobody is being described.

using Bunit;
using Bunit.TestDoubles;
using CircleAI.Assistant;
using CircleAI.Career;
using Microsoft.Extensions.DependencyInjection;
using CareerScreen = CircleAI.Samples.Shared.Pages.Career;
using JobSpecScreen = CircleAI.Samples.Shared.Pages.JobSpec;
using YouScreen = CircleAI.Samples.Shared.Pages.You;

namespace CircleAI.Samples.Ui.Tests;

public class AManagerMakesACvTests : TestContext
{
    /// <summary>The phone's host without the phone: the same interviewer, and a file written down instead of shared.</summary>
    private sealed class OnThisMachine(string database) : ICareerInterview
    {
        private readonly CareerInterviewer _interviewer = new(database);
        public int Saved { get; private set; }

        public Task AboutAsync(string? section, CancellationToken ct = default) { _interviewer.About(section); return Task.CompletedTask; }
        public Task<CareerStep> StepAsync(CancellationToken ct = default) => Task.FromResult(_interviewer.Step());
        public Task AnswerAsync(string text, CancellationToken ct = default) { _interviewer.Answer(text); return Task.CompletedTask; }
        public Task<KeptAnswer?> KeepAsync(string text, CancellationToken ct = default) => Task.FromResult(_interviewer.Answer(text));
        public Task RewordAsync(KeptAnswer kept, string better, CancellationToken ct = default) { _interviewer.Reword(kept, better); return Task.CompletedTask; }
        public Task<IReadOnlyList<CvLine>> PreviewAsync(CancellationToken ct = default) => Task.FromResult(ProfileToCv.Lines(_interviewer.Cv()));
        public Task<string> ProgressAsync(CancellationToken ct = default) => Task.FromResult(_interviewer.Progress());
        public Task<string> SaveAsync(CancellationToken ct = default) { Saved++; return Task.FromResult("Saved as CV-Naledi-Khumalo.pdf."); }
    }

    /// <summary>A slow phone: each wording comes when the test says, in the order it was asked for.</summary>
    private sealed class Slow : ICareerArticulator
    {
        public List<(KeptAnswer Kept, TaskCompletionSource<string?> Comes, CancellationToken Ct)> Asked { get; } = [];
        public Task<string?> SuggestAsync(string rawAnswer, CancellationToken ct = default) => throw new InvalidOperationException("the question has moved on");
        public Task<string?> SuggestAsync(KeptAnswer kept, CancellationToken ct = default)
        {
            var comes = new TaskCompletionSource<string?>();
            Asked.Add((kept, comes, ct));
            return comes.Task;
        }
    }

    private sealed class Aims : IJobSpecTailor
    {
        public int Saved { get; private set; }
        public TaskCompletionSource<TailorResult> Brain { get; } = new();
        public Task<TailorResult?> FirstLookAsync(string advert, CancellationToken ct = default) =>
            Task.FromResult<TailorResult?>(new TailorResult(true, "The advert asks for SAP and health and safety: those come first."));
        public Task<TailorResult> TailorAsync(string advert, IProgress<string>? progress = null, CancellationToken ct = default) => Brain.Task;
        public Task<string> SaveAsync(CancellationToken ct = default) { Saved++; return Task.FromResult("Saved as CV-Naledi-Khumalo-Regional-Operations-Manager.pdf."); }

        public TaskCompletionSource<string?> OtherWords { get; } = new();
        public string? AskedToWord { get; private set; }
        public string? Sent { get; private set; }
        public Task<string?> LetterAsync(CancellationToken ct = default) => Task.FromResult<string?>("I am applying for the position.\n\nMy CV is attached.");
        public Task<string?> WordLetterAsync(string letter, CancellationToken ct = default) { AskedToWord = letter; return OtherWords.Task; }
        public Task<string> SaveWithLetterAsync(string letter, CancellationToken ct = default) { Sent = letter; return Task.FromResult("Saved as a CV and a letter."); }
    }

    private sealed class HasSkills : IProfile
    {
        public Task<Profile> LoadAsync(CancellationToken ct = default) => Task.FromResult(new Profile([],
            [new ProfileSection("history", "Work", [], "Where you have worked"), new ProfileSection("skill", "Skills", [new ProfileEntry(1, "SAP", "")], "What you can do")], 0.5, ""));
        public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(string section, long id, CancellationToken ct = default) => Task.CompletedTask;
        public Task ForgetAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static void Press(IRenderedFragment screen, string label) =>
        screen.FindAll("button").Single(b => b.TextContent.Trim() == label).Click();

    [Fact]
    public void From_the_first_question_to_a_saved_CV()
    {
        var dir = Directory.CreateTempSubdirectory("circleai-cv-screen-").FullName;
        try
        {
            this.WireEverything();
            var interview = new OnThisMachine(Path.Combine(dir, "career.db"));
            Services.AddSingleton<ICareerInterview>(interview);
            var cut = RenderComponent<CareerScreen>();

            void Answer(string asked, string typed)
            {
                cut.WaitForAssertion(() => Assert.Contains(asked, cut.Find(".question").TextContent));
                cut.Find(".answer").Input(typed);
                Press(cut, "Next");
            }

            Answer("full name", "Naledi Khumalo");
            Answer("number", "071 555 0134");
            Answer("email", "naledi.khumalo@example.com");
            Answer("kind of work", "Operations manager");
            Answer("Where do you live", "Kempton Park, Ekurhuleni");
            Answer("last work", "Warehouse operations manager");
            Answer("Who was that for", "Bluegum Distributors");
            Answer("when was that", "Since January 2023, still there");
            Assert.Equal("TEXTAREA", cut.Find(".answer").TagName, ignoreCase: true);      // what they did gets room to be read
            Answer("actually do there", "I run two shifts with 34 people.\nI cut stock losses from R1,200,000 to R480,000.");
            Answer("before that", "Night shift team leader");
            Answer("Who was that for", "skip");
            Answer("when was that", "2019 to 2022");
            Answer("actually do there", "skip");
            Answer("before that", "no");
            Answer("good at", "SAP and Excel, health and safety");
            Answer("licence", "skip");
            Answer("school", "National Diploma in Logistics, University of Johannesburg, 2016");
            Answer("languages", "English, isiZulu and Sesotho");
            Answer("Who can an employer ask", "Thandi Mokoena, my manager at Bluegum, 082 555 0188");
            Answer("somebody else", "no");
            Answer("Anything else", "I have managed people for four years.");

            cut.WaitForAssertion(() => Assert.Contains("That is everything I need", cut.Markup));
            Assert.Equal("Your CV is ready", cut.Find(".progress").TextContent.Trim());
            var paper = cut.FindAll(".paper div").Select(d => d.TextContent).Where(t => t.Length > 0).ToList();
            Assert.Contains("naledi.khumalo@example.com", paper[2]);
            Assert.Contains("January 2023 – Present", paper);
            Assert.Contains("•  I cut stock losses from R1,200,000 to R480,000", paper);
            Assert.Contains("Night shift team leader — Self-employed", paper);
            Assert.Contains("English  •  isiZulu  •  Sesotho", paper);
            Assert.Contains("Thandi Mokoena — Manager at Bluegum", paper);

            // The skills are a cloud, in the sizes they are printed in.
            Assert.Equal(["SAP and Excel", "Health and safety"], cut.FindAll(".cv-cloud .cv-word").Select(w => w.TextContent));
            Assert.Equal("SAP and Excel", cut.Find(".cv-cloud .cv-word-3").TextContent);

            Press(cut, "Save my CV");
            cut.WaitForAssertion(() => Assert.Contains("Saved as CV-Naledi-Khumalo.pdf", cut.Find(".saved").TextContent));
            Assert.Equal(1, interview.Saved);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_questions_go_on_while_the_brain_looks_for_better_words_and_each_lands_where_it_belongs()
    {
        // ANGELDUST, 2026-12-17: "Wording it better…" under a manager's first line, for five minutes, with Next greyed out.
        var dir = Directory.CreateTempSubdirectory("circleai-cv-screen-").FullName;
        try
        {
            this.WireEverything();
            var slow = new Slow();
            Services.AddSingleton<ICareerInterview>(new OnThisMachine(Path.Combine(dir, "career.db")));
            Services.AddSingleton<ICareerArticulator>(slow);
            var cut = RenderComponent<CareerScreen>();

            void Answer(string asked, string typed)
            {
                cut.WaitForAssertion(() => Assert.Contains(asked, cut.Find(".question").TextContent));
                cut.Find(".answer").Input(typed);
                Press(cut, "Next");
            }
            List<string> Paper() => cut.FindAll(".paper div").Select(d => d.TextContent).Where(t => t.Length > 0).ToList();

            Answer("full name", "Naledi Khumalo");
            Answer("number", "071 555 0134");
            Answer("email", "naledi@example.com");
            Answer("kind of work", "operations manager for warehouses");
            Answer("Where do you live", "Kempton Park");                                  // no waiting: the first wording is still out
            Assert.Contains("You can go on", cut.Markup);
            Answer("last work", "Warehouse operations manager");
            Answer("Who was that for", "Bluegum Distributors");
            Answer("when was that", "since 2023");
            Answer("actually do there", "I run two shifts with 34 people");
            Answer("before that", "Team leader");
            Assert.Contains("•  I run two shifts with 34 people", Paper());               // on the CV already, in her words
            Assert.Single(slow.Asked);                                                    // one at a time: it is one brain

            // The first offer, about an answer six questions ago. She takes it.
            slow.Asked[0].Comes.SetResult("Warehouse Operations Manager");
            cut.WaitForAssertion(() => Assert.Contains("You said: operations manager for warehouses", cut.Markup));
            Assert.Contains("Operations manager for warehouses", Paper());
            Press(cut, "Use this");
            cut.WaitForAssertion(() => Assert.Contains("Warehouse Operations Manager", Paper()));

            // The second is about the job it was said of, and she has begun another since.
            cut.WaitForAssertion(() => Assert.Equal(2, slow.Asked.Count));
            slow.Asked[1].Comes.SetResult("Managed two shifts of 34 people");
            cut.WaitForAssertion(() => Assert.Contains("Managed two shifts of 34 people", cut.Markup));
            cut.Find(".answer").Input("Highveld Cold Sto");                               // half typed, and it stays
            Press(cut, "Use this");
            cut.WaitForAssertion(() => Assert.Contains("•  Managed two shifts of 34 people", Paper()));
            Assert.DoesNotContain("•  I run two shifts with 34 people", Paper());
            Assert.Equal("Highveld Cold Sto", cut.Find(".answer").GetAttribute("value"));
            Assert.Contains("Who was that for", cut.Find(".question").TextContent);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Leaving_the_CV_takes_the_question_back_from_the_brain()
    {
        this.WireEverything();
        var slow = new Slow();
        Services.AddSingleton<ICareerInterview>(new FakeCareer());
        Services.AddSingleton<ICareerArticulator>(slow);
        var cut = RenderComponent<CareerScreen>();
        cut.Find(".answer").Input("I run two shifts");
        Press(cut, "Next");
        cut.WaitForAssertion(() => Assert.Single(slow.Asked));

        DisposeComponents();

        Assert.True(slow.Asked[0].Ct.IsCancellationRequested);
    }

    [Fact]
    public void The_CV_that_was_aimed_at_a_job_can_be_saved()
    {
        this.WireEverything();
        var aims = new Aims();
        Services.AddSingleton<IJobSpecTailor>(aims);
        var cut = RenderComponent<JobSpecScreen>();
        Assert.DoesNotContain("Save this CV", cut.Markup);

        // There is something to send at once, by the advert's own words, and the brain goes on reading.
        cut.Find("textarea.spec").Input("Regional Operations Manager, food distribution, Johannesburg East.");
        cut.Find("button.go").Click();
        cut.WaitForAssertion(() => Assert.Contains("The advert asks for SAP and health and safety", cut.Markup));
        Assert.Contains("You do not have to wait", cut.Markup);
        Press(cut, "Save this CV");
        cut.WaitForAssertion(() => Assert.Contains("Regional-Operations-Manager.pdf", cut.Markup));
        Assert.Equal(1, aims.Saved);

        // And what it makes of the advert takes the place of the first look when it comes.
        aims.Brain.SetResult(new TailorResult(true, "They ask for audits first."));
        cut.WaitForAssertion(() => Assert.Contains("They ask for audits first.", cut.Markup));
        Assert.DoesNotContain("You do not have to wait", cut.Markup);
        Press(cut, "Save this CV");
        Assert.Equal(2, aims.Saved);

        // Another job is another advert: the box is empty for it, and the last one's CV is not offered under it.
        Press(cut, "Aim at another job");
        Assert.Equal("", cut.Find("textarea.spec").GetAttribute("value") ?? "");
        Assert.Contains("Aim my CV at this job", cut.Markup);
        Assert.DoesNotContain("Save this CV", cut.Markup);
    }

    [Fact]
    public void The_cover_letter_is_there_at_once_is_hers_to_change_and_goes_with_the_CV()
    {
        this.WireEverything();
        var aims = new Aims();
        Services.AddSingleton<IJobSpecTailor>(aims);
        var cut = RenderComponent<JobSpecScreen>();
        Assert.DoesNotContain("cover letter", cut.Markup);          // not before there is a job to write it for
        cut.Find("textarea.spec").Input("Regional Operations Manager, food distribution, Johannesburg East.");
        cut.Find("button.go").Click();

        Press(cut, "Write a cover letter");
        cut.WaitForAssertion(() => Assert.StartsWith("I am applying", cut.Find("textarea.letter").GetAttribute("value")));

        // She changes it, and asks for better words for what she changed it to; hers stays until she takes the other.
        cut.Find("textarea.letter").Input("I am applying for this job.\n\nMy CV is attached.");
        Press(cut, "Word it better");
        cut.WaitForAssertion(() => Assert.Contains("You can go on", cut.Markup));
        Assert.Equal("I am applying for this job.\n\nMy CV is attached.", aims.AskedToWord);
        aims.OtherWords.SetResult("I would like to apply for this job.\n\nMy CV is attached.");
        cut.WaitForAssertion(() => Assert.Contains("A clearer way to say it", cut.Markup));
        Assert.Equal("I am applying for this job.\n\nMy CV is attached.", cut.Find("textarea.letter").GetAttribute("value"));
        Press(cut, "Use this");
        cut.WaitForAssertion(() => Assert.StartsWith("I would like", cut.Find("textarea.letter").GetAttribute("value")));

        Press(cut, "Send CV and letter");
        cut.WaitForAssertion(() => Assert.Contains("Saved as a CV and a letter.", cut.Markup));
        Assert.Equal("I would like to apply for this job.\n\nMy CV is attached.", aims.Sent);
    }

    [Fact]
    public void Saying_an_answer_is_seen_to_be_listened_to()
    {
        this.WireEverything();
        Services.AddSingleton<ICareerInterview>(new OnThisMachine(Path.Combine(Directory.CreateTempSubdirectory("circleai-cv-said-").FullName, "career.db")));
        var heard = new Queue<string?>([null, "Naledi Khumalo"]);
        TaskCompletionSource? spoken = null;
        CancellationToken left = default;
        Services.AddSingleton<IConversation>(new FakeConversation
        {
            Dictates = async (updates, ct) =>
            {
                left = ct;
                updates.Report(new TurnState(TurnPhase.Listening));
                await (spoken = new TaskCompletionSource()).Task;
                updates.Report(new TurnState(TurnPhase.Thinking));
                var words = heard.Dequeue();
                updates.Report(words is null ? new TurnState(TurnPhase.Idle, Detail: "I did not catch that.") : new TurnState(TurnPhase.Idle, Heard: words));
                return words;
            },
        });
        var cut = RenderComponent<CareerScreen>();

        // In the card, under the button that was pressed, and not below the whole CV.
        cut.FindAll("button").First(b => b.TextContent.Trim().StartsWith("Say it")).Click();
        cut.WaitForAssertion(() => Assert.Equal("Listening… say it now.", cut.Find(".card .saved").TextContent));
        spoken!.SetResult();
        cut.WaitForAssertion(() => Assert.Equal("I did not catch that.", cut.Find(".card .saved").TextContent));

        // Said again and heard: the words are in the box to be read over, and the line has gone.
        cut.WaitForAssertion(() => Assert.False(cut.FindAll("button").First(b => b.TextContent.Trim().StartsWith("Say it")).HasAttribute("disabled")));
        cut.FindAll("button").First(b => b.TextContent.Trim().StartsWith("Say it")).Click();
        cut.WaitForAssertion(() => Assert.Equal("Listening… say it now.", cut.Find(".card .saved").TextContent));
        spoken!.SetResult();
        cut.WaitForAssertion(() => Assert.Equal("Naledi Khumalo", cut.Find(".answer").GetAttribute("value")));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".saved")));

        // The microphone is not left open on a screen nobody is on.
        Assert.False(left.IsCancellationRequested);
        DisposeComponents();
        Assert.True(left.IsCancellationRequested);
    }

    [Fact]
    public void What_she_changed_while_the_brain_was_at_it_is_not_written_over()
    {
        this.WireEverything();
        var aims = new Aims();
        Services.AddSingleton<IJobSpecTailor>(aims);
        var cut = RenderComponent<JobSpecScreen>();
        cut.Find("textarea.spec").Input("Regional Operations Manager, food distribution, Johannesburg East.");
        cut.Find("button.go").Click();
        Press(cut, "Write a cover letter");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("textarea.letter")));
        Press(cut, "Word it better");
        cut.Find("textarea.letter").Input("I can start on Monday.");

        aims.OtherWords.SetResult("I would like to apply for the position.\n\nMy CV is attached.");

        cut.WaitForAssertion(() => Assert.Contains("You changed the letter meanwhile", cut.Markup));
        Assert.DoesNotContain("A clearer way to say it", cut.Markup);
        Assert.Equal("I can start on Monday.", cut.Find("textarea.letter").GetAttribute("value"));
    }

    [Fact]
    public void A_brain_that_could_not_be_asked_does_not_call_the_letter_good()
    {
        this.WireEverything();
        var aims = new Aims();
        Services.AddSingleton<IJobSpecTailor>(aims);
        var cut = RenderComponent<JobSpecScreen>();
        cut.Find("textarea.spec").Input("Regional Operations Manager, food distribution, Johannesburg East.");
        cut.Find("button.go").Click();
        Press(cut, "Write a cover letter");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("textarea.letter")));
        Press(cut, "Word it better");

        aims.OtherWords.SetException(new InvalidOperationException("Circle AI could not answer just now."));

        cut.WaitForAssertion(() => Assert.Contains("Circle AI could not answer just now.", cut.Markup));
        Assert.DoesNotContain("It is good as it is", cut.Markup);
        Assert.Contains("My CV is attached.", cut.Find("textarea.letter").GetAttribute("value"));      // and it is still there to send
    }

    [Fact]
    public void A_brain_that_cannot_read_the_advert_does_not_take_the_first_look_away()
    {
        this.WireEverything();
        var aims = new Aims();
        Services.AddSingleton<IJobSpecTailor>(aims);
        var cut = RenderComponent<JobSpecScreen>();
        cut.Find("textarea.spec").Input("Regional Operations Manager, food distribution, Johannesburg East.");
        cut.Find("button.go").Click();

        aims.Brain.SetResult(new TailorResult(false, "Could not read that advert."));

        cut.WaitForAssertion(() => Assert.DoesNotContain("You do not have to wait", cut.Markup));
        Assert.Contains("The advert asks for SAP", cut.Markup);
        Assert.Contains("Save this CV", cut.Markup);
        Assert.DoesNotContain("Could not read", cut.Markup);
    }

    [Theory]
    [InlineData("Skills", "Add another", "career?about=skill")]             // one is there already
    [InlineData("Work", "Tell it about this", "career?about=history")]      // and here there is none yet
    public void A_section_can_always_be_added_to(string section, string button, string leads)
    {
        this.WireEverything();
        Services.AddSingleton<IProfile>(new HasSkills());
        var cut = RenderComponent<YouScreen>();

        cut.FindAll("button.fold").Single(b => b.TextContent.Contains(section, StringComparison.Ordinal)).Click();
        Press(cut, button);

        Assert.EndsWith(leads, Services.GetRequiredService<FakeNavigationManager>().Uri, StringComparison.Ordinal);
    }

    [Fact]
    public void Coming_to_add_a_skill_the_question_is_about_skills()
    {
        var dir = Directory.CreateTempSubdirectory("circleai-cv-screen-").FullName;
        try
        {
            this.WireEverything();
            Services.AddSingleton<ICareerInterview>(new OnThisMachine(Path.Combine(dir, "career.db")));
            Services.GetRequiredService<FakeNavigationManager>().NavigateTo("career?about=skill");

            var cut = RenderComponent<CareerScreen>();

            cut.WaitForAssertion(() => Assert.Contains("What else are you good at?", cut.Find(".question").TextContent));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
