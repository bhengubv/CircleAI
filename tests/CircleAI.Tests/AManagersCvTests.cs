using CircleAI.Assistant;
using CircleAI.Career;
using CircleAI.Documents;
using Xunit;
using Mg = MigraDoc.DocumentObjectModel;

namespace CircleAI.Tests;

/// <summary>
/// The CV interview, answered from the first question to the last by somebody who would use it: a warehouse operations manager
/// with four years in the job, two jobs before it, and an advert for the next step up.
/// </summary>
/// <remarks>
/// NO TEST HAD EVER ANSWERED A QUESTION (2026-12-17). Run by hand it could not be finished: "skip" asked the same thing again,
/// one job was all it would hear of, an email address was never asked for, and "from R1,200,000 to R480,000" was printed in
/// five pieces. What is checked here is the page an employer is sent, word for word.
/// </remarks>
public sealed class AManagersCvTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "circleai-cv-" + Guid.NewGuid().ToString("N"));
    private readonly CareerInterviewer _asks;

    public AManagersCvTests() => _asks = new CareerInterviewer(Path.Combine(_dir, "career.db"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* the temp folder is cleaned in its own time */ }
    }

    // What is asked, and what she types. Nobody is being described: the person, the companies and the numbers are made up.
    private static readonly (string Asked, string Typed)[] Naledi =
    [
        ("full name", "Naledi Khumalo"),
        ("number should an employer call", "071 555 0134"),
        ("email address", "naledi.khumalo@example.com"),
        ("kind of work", "Operations manager, warehousing and distribution"),
        ("Where do you live", "I live in Kempton Park, Ekurhuleni"),
        ("last work", "Warehouse operations manager"),
        ("Who was that for", "Bluegum Distributors (Pty) Ltd"),
        ("when was that", "Since January 2023 and I am still there"),
        ("actually do there", "I run two shifts with 34 people and three team leaders. I cut stock losses from R1,200,000 to R480,000 a year. "
                            + "I brought overtime down by 22% and I look after a budget of R9.5 million."),
        ("before that", "Night shift team leader"),
        ("Who was that for", "Bluegum Distributors (Pty) Ltd"),
        ("when was that", "June 2019 to December 2022"),
        ("actually do there", "Led 12 pickers and packers\nTrained new staff on the scanners and the forklift rules"),
        ("before that", "Stock controller"),
        ("Who was that for", "Highveld Cold Storage"),
        ("when was that", "2016 to 2019"),
        ("actually do there", "Counted stock every week and followed up on the differences."),
        ("before that", "No, that's all"),
        ("good at", "Leading teams, budgeting and forecasting, SAP and Excel, labour relations, disciplinary hearings, health and safety"),
        ("licence or certificate", "Code 8 driver's licence, First Aid Level 2"),
        ("school or training", "National Diploma in Logistics, University of Johannesburg, finished in 2016. Matric, 2013"),
        ("languages", "English, isiZulu, Sesotho and Afrikaans"),
        ("Who can an employer ask", "Thandi Mokoena, my manager at Bluegum Distributors, 082 555 0188"),
        ("somebody else", "Peter Nkosi, he was my manager at Highveld Cold Storage, 083 555 0199, peter.nkosi@example.com"),
        ("somebody else", "No."),
        ("Anything else", "I have managed people for four years and I am looking for a regional role. I am used to shift work, audits and monthly targets."),
    ];

    private const string Advert =
        "Regional Operations Manager - food distribution, Johannesburg East\n"
        + "You will lead three depots and their managers, own the operating budget, and bring down shrinkage and overtime. "
        + "Every site must pass its health and safety audits.\n"
        + "You need a diploma in logistics, 3 to 5 years in warehouse management, SAP and Excel, and experience of "
        + "disciplinary hearings. A driver's licence is a must. isiZulu or Sesotho is an advantage.";

    private void Interview(IEnumerable<(string Asked, string Typed)> answers)
    {
        foreach (var (asked, typed) in answers)
        {
            var step = _asks.Step();
            Assert.False(step.Done, $"it stopped asking before \"{asked}\"");
            Assert.Contains(asked, step.Question);
            _asks.Answer(typed);
        }
    }

    // ANSWERED ONCE, AND READ BY EVERY TEST THAT NEEDS THE RECORD IT LEFT. Each answer is a write of its own to a file, as on a
    // phone, and eight tests answering all twenty-three of them were minutes on a slow disk.
    private static readonly Lazy<byte[]> Told = new(() =>
    {
        using var once = new AManagersCvTests();
        once.Interview(Naledi);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(Path.Combine(once._dir, "career.db"));
    });

    private void TheInterviewIsOver()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "career.db"), Told.Value);
    }

    [Fact]
    public void The_whole_interview_ends_in_the_CV_an_employer_would_want_to_read()
    {
        TheInterviewIsOver();

        Assert.True(_asks.Step().Done);
        Assert.Equal("Your CV is ready", _asks.Progress());
        Assert.Equal(
        [
            "Naledi Khumalo",
            "Operations manager, warehousing and distribution",
            "Kempton Park, Ekurhuleni  •  071 555 0134  •  naledi.khumalo@example.com",
            "SUMMARY",
            "I have managed people for four years and I am looking for a regional role. I am used to shift work, audits and monthly targets.",
            "EXPERIENCE",
            "Warehouse operations manager — Bluegum Distributors (Pty) Ltd",
            "January 2023 – Present",
            "•  I run two shifts with 34 people and three team leaders",
            "•  I cut stock losses from R1,200,000 to R480,000 a year",
            "•  I brought overtime down by 22% and I look after a budget of R9.5 million",
            "Night shift team leader — Bluegum Distributors (Pty) Ltd",
            "June 2019 – December 2022",
            "•  Led 12 pickers and packers",
            "•  Trained new staff on the scanners and the forklift rules",
            "Stock controller — Highveld Cold Storage",
            "2016 – 2019",
            "•  Counted stock every week and followed up on the differences",
            "EDUCATION",
            "National Diploma in Logistics — University of Johannesburg",
            "2016",
            "Matric",
            "2013",
            "SKILLS",
            "Disciplinary hearings  •  SAP and Excel  •  Leading teams  •  Budgeting and forecasting  •  Labour relations  •  Health and safety",
            "CERTIFICATIONS",
            "•  Code 8 driver's licence",
            "•  First Aid Level 2",
            "LANGUAGES",
            "English  •  isiZulu  •  Sesotho  •  Afrikaans",
            "REFERENCES",
            "Thandi Mokoena — Manager at Bluegum Distributors",
            "082 555 0188",
            "Peter Nkosi — Manager at Highveld Cold Storage",
            "083 555 0199  •  peter.nkosi@example.com",
        ], Shown(_asks.Cv()));
    }

    [Fact]
    public void In_the_skills_cloud_what_her_work_shows_is_the_largest()
    {
        TheInterviewIsOver();

        // Two jobs say "team", one says "budget", and nothing else she told shows the rest: those are in her own order. And it
        // has the shape of a cloud: the largest in the middle, the smallest at the ends.
        Assert.Equal(
        [
            new CvSkill("Disciplinary hearings", 1), new CvSkill("SAP and Excel", 2),
            new CvSkill("Leading teams", 3), new CvSkill("Budgeting and forecasting", 3),
            new CvSkill("Labour relations", 2), new CvSkill("Health and safety", 1),
        ], _asks.Cv().Cloud);

        // Aimed at a job, what they ask for is the largest, whatever else is true of it.
        var aimed = ProfileToCv.Render(Profile(), ProfileTailoring.Parse("SKILLS: " + Profile().Skills.Single(s => s.Name == "Labour relations").Id, Profile()));
        Assert.Equal([new CvSkill("Labour relations", 3)], aimed.Cloud);

        // The screen draws the same words at the same sizes as the page.
        var cloud = ProfileToCv.Lines(_asks.Cv()).Single(l => l.Kind == CvLineKind.Cloud);
        Assert.Equal(_asks.Cv().Cloud.Select(s => (s.Name, s.Weight)), cloud.Words.Select(w => (w.Text, w.Weight)));
    }

    [Fact]
    public void No_skill_in_the_cloud_is_cut_in_two_at_the_end_of_a_line()
    {
        // Six skills are two lines of it, and "Budgeting and forecasting" stood half on each.
        TheInterviewIsOver();
        var cloud = SingleColumnCvTemplate.Build(_asks.Cv()).LastSection.Elements.OfType<Mg.Paragraph>()
            .Single(p => p.Format.Alignment == Mg.ParagraphAlignment.Center);
        var lines = new List<string> { "" };
        foreach (var part in cloud.Elements.Cast<Mg.DocumentObject>())
            if (part is Mg.Character) lines.Add("");
            else lines[^1] += Words(((Mg.FormattedText)part).Elements);

        Assert.Equal(["Disciplinary hearings  •  SAP and Excel  •  Leading teams  •  ", "Budgeting and forecasting  •  Labour relations  •  Health and safety"], lines);
    }

    [Theory]
    [InlineData(1, "3")]
    [InlineData(2, "3 2")]
    [InlineData(4, "3 3 2 1")]
    [InlineData(9, "3 3 3 2 2 2 1 1 1")]
    public void A_cloud_has_a_third_of_each_size(int skills, string sizes)
        => Assert.Equal(sizes, string.Join(' ', SkillCloud.Steps(skills)));

    [Theory]
    [InlineData("Thandi Mokoena, my manager at Bluegum, 082 555 0188", "Thandi Mokoena/Manager at Bluegum/082 555 0188/")]
    [InlineData("My old manager Thandi Mokoena, you can call her on +27 82 555 0188.", "Thandi Mokoena/Old manager/+27 82 555 0188/")]
    [InlineData("Thandi Mokoena 0825550188", "Thandi Mokoena//0825550188/")]
    [InlineData("Peter Nkosi, team leader, peter@example.com", "Peter Nkosi/Team leader//peter@example.com")]
    [InlineData("Thandi Mokoena, my manager, 082 555 0188 and Peter Nkosi, 083 555 0199", "Thandi Mokoena/Manager/082 555 0188/|Peter Nkosi//083 555 0199/")]
    [InlineData("Pastor Dube", "Pastor Dube///")]
    public void A_reference_is_who_they_are_how_they_know_her_and_how_to_reach_them(string said, string people)
        => Assert.Equal(people.Split('|'), CareerAnswers.Referees(said).Select(r => $"{r.Name}/{r.Relation}/{r.Phone}/{r.Email}"));

    [Fact]
    public async Task The_cover_letter_says_what_she_said_and_answers_the_advert()
    {
        TheInterviewIsOver();
        var spec = new JobSpec("Regional Operations Manager - food distribution, Johannesburg East", null, Advert + "\nContact: Ms Nomsa Dlamini, Umlazi Foods (Pty) Ltd.");

        var letter = LetterWriter.Compose(Profile(), spec, new DateOnly(2026, 12, 17));

        Assert.Equal(
        [
            "I am applying for the position of Regional Operations Manager. I work as a warehouse operations manager at Bluegum Distributors (Pty) Ltd, "
                + "and have done since January 2023.",
            "I run two shifts with 34 people and three team leaders. I cut stock losses from R1,200,000 to R480,000 a year. "
                + "I brought overtime down by 22% and I look after a budget of R9.5 million.",
            "You ask for leading teams, budgeting and forecasting, health and safety, SAP and Excel, and disciplinary hearings: those are among the things I do well. "
                + "I have a National Diploma in Logistics from the University of Johannesburg (2016) and a Code 8 driver's licence. "
                + "I speak English, isiZulu, Sesotho and Afrikaans.",
            "I have managed people for four years and I am looking for a regional role. I am used to shift work, audits and monthly targets.",
            "My CV is attached. I would be glad to come and tell you more. You can reach me on 071 555 0134 or at naledi.khumalo@example.com.",
        ], letter.Body);
        Assert.Equal(("Application for Regional Operations Manager", "17 December 2026", "Dear Ms Dlamini,", "Yours sincerely,"),
                     (letter.Subject, letter.Date, letter.EffectiveGreeting, letter.EffectiveClosing));
        Assert.Equal(("Ms Nomsa Dlamini", "Umlazi Foods (Pty) Ltd."), (letter.RecipientName, letter.RecipientCompany));

        // What she changes is what is sent, paragraph by paragraph, and nothing else of the letter moves.
        var hers = LetterWriter.WithText(letter, LetterWriter.TextOf(letter).Replace("I would be glad", "I would be very glad") + "\n\nI can start in\nFebruary.\n\n");
        Assert.Equal(6, hers.Body.Count);
        Assert.Contains("I would be very glad", hers.Body[4]);
        Assert.Equal("I can start in February.", hers.Body[5]);
        Assert.Equal(letter with { Body = hers.Body }, hers);

        var pdf = await new PdfSharpDocumentEngine().RenderAsync(new DocumentRequest(DocumentKind.CoverLetter, letter));
        Assert.Equal("%PDF"u8.ToArray(), pdf.Bytes[..4]);
        if (Environment.GetEnvironmentVariable("CIRCLEAI_CV_OUT") is { Length: > 0 } folder)
            await File.WriteAllBytesAsync(Path.Combine(folder, "cover-letter.pdf"), pdf.Bytes);
    }

    [Fact]
    public void A_letter_from_somebody_with_little_to_tell_claims_nothing_for_them()
    {
        var p = CareerProfile.Empty with
        {
            Identity = new ProfileIdentity("Sipho Dube", Phone: "073 555 0122"),
            History = [new ProfileHistory("I sold fruit at the taxi rank", "", Formal: false, Start: "About two years, until last winter", End: "", Achievements: ["Handled cash every day", "Stock and deliveries", "Feed for the goats"], Id: 1)],
        };
        var letter = LetterWriter.Compose(p, new JobSpec("Cashier", null, "Cashier wanted for a shop in Durban. Must be honest."), new DateOnly(2026, 12, 17));

        Assert.Equal(
        [
            "I am applying for the position of Cashier. I sold fruit at the taxi rank.",
            "I handled cash every day. My work there: stock and deliveries. My work there: feed for the goats.",
            "My CV is attached. I would be glad to come and tell you more. You can reach me on 073 555 0122.",
        ], letter.Body);
        Assert.Equal(("Dear Hiring Manager,", "Yours faithfully,", ""), (letter.EffectiveGreeting, letter.EffectiveClosing, letter.RecipientCompany));
    }

    [Fact]
    public void Other_words_for_the_letter_are_offered_only_when_nothing_in_it_changed()
    {
        const string Letter = "I cut stock losses from R1,200,000 to R480,000 a year. You can reach me on 071 555 0134.";
        Assert.Equal("I reduced annual stock losses from R1,200,000 to R480,000. Please call me on 071 555 0134.",
                     LetterWriter.Parse("I reduced annual stock losses from R1,200,000 to R480,000. Please call me on 071 555 0134.", Letter));
        Assert.Null(LetterWriter.Parse("I reduced stock losses by 60%. Please call me on 071 555 0134.", Letter));                                          // a figure of its own
        Assert.Null(LetterWriter.Parse("I cut losses from R1,200,000 to R480,000 at [Company]. You can reach me on 071 555 0134.", Letter));                 // something to fill in
        Assert.Null(LetterWriter.Parse("Sure!", Letter));

        // The greeting and the signature are on the letter already.
        Assert.Equal("I reduced losses from R1,200,000 to R480,000 a year. Please call me on 071 555 0134.",
                     LetterWriter.Parse("Here is the letter:\n\nDear Hiring Manager,\n\nI reduced losses from R1,200,000 to R480,000 a year. Please call me on 071 555 0134.\n\nYours sincerely,\nNaledi Khumalo", Letter));

        // A short paragraph is not a signature.
        Assert.Equal("I would like to apply.\n\nplease find my CV attached", LetterWriter.Parse("I would like to apply.\n\nplease find my CV attached", "I am applying.\n\nMy CV is attached."));

        // A paragraph that lost a figure stays as she had it, and the others are offered.
        Assert.Equal("I would like to apply for this job.\n\nI cut overtime by 22%.\n\nPlease find my CV attached.",
                     LetterWriter.Parse("I would like to apply for this job.\n\nI made less overtime necessary.\n\nPlease find my CV attached.",
                                        "I am applying for this job.\n\nI cut overtime by 22%.\n\nMy CV is attached."));
    }

    [Fact]
    public void Only_the_letter_back_as_it_was_is_good_as_it_is()
    {
        // ANGELDUST, 2026-12-18: the service let the brain write 53 tokens of the letter and cut it off, and the screen said
        // "It is good as it is". Neither a cut-off letter nor a useless reply is the letter back.
        const string Letter = "I am applying for the position of Regional Operations Manager.\n\nI cut overtime by 22% and look after a budget of R9.5 million.";
        foreach (var reply in new[] { "I would like to apply for the position of Regional Operations", "Sure!", "", null })
        {
            Assert.Null(LetterWriter.Parse(reply, Letter));
            Assert.False(LetterWriter.SaidTheSame(reply, Letter));
        }

        // The same letter back, with or without a greeting and a signature: there it is true.
        Assert.True(LetterWriter.SaidTheSame(Letter, Letter));
        Assert.True(LetterWriter.SaidTheSame("Here is the letter:\n\nDear Ms Dlamini,\n\n" + Letter + "\n\nYours sincerely,\nNaledi Khumalo", Letter));

        // And the screen is told the difference: a failure it can show, never a verdict on the letter (JobSpecTailor is Android's).
        var tailor = ReadSource("src", "CircleAI", "Assistant.Device", "JobSpecTailor.cs");
        Assert.Contains("if (LetterWriter.SaidTheSame(reply, letter)) return null;\n        throw new InvalidOperationException(LetterWriter.CouldNotWordIt);",
                        tailor.Replace("\r\n", "\n"));
        Assert.DoesNotContain("good as it is", LetterWriter.CouldNotWordIt);
    }

    private static string ReadSource(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!, .. parts]));
    }

    [Fact]
    public async Task The_page_that_is_sent_says_what_the_screen_said_in_the_same_order()
    {
        TheInterviewIsOver();
        var cv = _asks.Cv();

        // The printed page marks its own bullets; everything else is the same words, line for line.
        Assert.Equal(Shown(cv).Select(l => l.TrimStart('•', ' ')), Printed(SingleColumnCvTemplate.Build(cv)));

        var pdf = await new PdfSharpDocumentEngine().RenderAsync(new DocumentRequest(DocumentKind.Cv, cv));
        Assert.Equal("%PDF"u8.ToArray(), pdf.Bytes[..4]);

        // To look at, when somebody wants to: the page itself is judged by eye.
        if (Environment.GetEnvironmentVariable("CIRCLEAI_CV_OUT") is { Length: > 0 } folder)
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, "cv-everything.pdf"), pdf.Bytes);
            var aimed = await new PdfSharpDocumentEngine().RenderAsync(new DocumentRequest(DocumentKind.Cv, ProfileToCv.Render(Profile(), Aimed(Profile()))));
            await File.WriteAllBytesAsync(Path.Combine(folder, "cv-aimed.pdf"), aimed.Bytes);
        }
    }

    [Fact]
    public void Aimed_at_an_advert_the_skills_it_asks_for_come_first_and_no_job_goes_missing()
    {
        TheInterviewIsOver();
        var profile = Profile();

        // The brain is shown every fact by its number, and the advert.
        var prompt = ProfileTailoring.BuildPrompt(profile, new JobSpec("Regional Operations Manager", null, Advert));
        Assert.Contains("SAP and Excel", prompt);
        Assert.Contains("I cut stock losses from R1,200,000 to R480,000 a year", prompt);
        Assert.Contains("three depots", prompt);

        var aimed = ProfileToCv.Render(profile, Aimed(profile));
        Assert.Equal(["Health and safety", "SAP and Excel", "Disciplinary hearings"], aimed.Skills);
        Assert.Equal(["Warehouse operations manager", "Night shift team leader", "Stock controller"], aimed.Experience.Select(e => e.Title));
        Assert.Equal(["English", "isiZulu", "Sesotho", "Afrikaans"], aimed.Languages!);
    }

    [Fact]
    public void The_adverts_own_words_are_enough_to_aim_it_and_nothing_it_names_is_dropped()
    {
        TheInterviewIsOver();
        var profile = Profile();
        var spec = new JobSpec("Regional Operations Manager", null, Advert);

        // At once, with no brain: what it asks for, in the order it asks, and then the rest.
        var first = ProfileTailoring.ByWords(profile, spec);
        Assert.Equal(["Leading teams", "Budgeting and forecasting", "Health and safety", "SAP and Excel", "Disciplinary hearings", "Labour relations"],
                     ProfileToCv.Render(profile, first).Skills);
        Assert.Equal("The advert asks for leading teams, budgeting and forecasting, health and safety, SAP and Excel, and disciplinary hearings: those come first.",
                     first.Reasoning);

        // WHAT THE 9B ANSWERED ON ANGELDUST: a good order, without "SAP and Excel", which the advert asks for by name.
        long Skill(string name) => profile.Skills.Single(s => s.Name == name).Id;
        var brain = $"WORK: {profile.History[0].Id}\nSKILLS: {Skill("Disciplinary hearings")}, {Skill("Health and safety")}, {Skill("Budgeting and forecasting")}\n"
                  + "WHY: Experience reducing stock losses addresses shrinkage control.";
        var aimed = ProfileTailoring.Parse(brain, profile, spec);
        Assert.Equal(["Disciplinary hearings", "Health and safety", "Budgeting and forecasting", "Leading teams", "SAP and Excel"],
                     ProfileToCv.Render(profile, aimed).Skills);
        Assert.Equal("Experience reducing stock losses addresses shrinkage control.", aimed.Reasoning);

        // A small brain that answers with prose has chosen nothing, and the advert's words decide.
        Assert.Equal(first.SkillIds, ProfileTailoring.Parse("I think you are a great fit for this job!", profile, spec).SkillIds);
    }

    [Theory]
    [InlineData("Regional Operations Manager - food distribution, Johannesburg East", "Regional Operations Manager")]
    [InlineData("Driver (Code 14)", "Driver")]
    [InlineData("Senior Warehouse And Distribution Operations Manager Gauteng", "Senior Warehouse And Distribution")]
    [InlineData("Cook", "Cook")]
    public void The_CV_for_a_job_is_named_after_it(string title, string name)
        => Assert.Equal(name, ProfileTailoring.ShortTitle(title));

    [Fact]
    public void An_advert_that_names_none_of_it_leaves_the_order_alone()
    {
        TheInterviewIsOver();
        var profile = Profile();
        var choice = ProfileTailoring.ByWords(profile, new JobSpec("Pastry chef", null, "Bake bread and cakes at four in the morning."));
        Assert.Equal(profile.Skills.Select(s => s.Id), choice.SkillIds);
        Assert.Contains("none of your skills", choice.Reasoning);
    }

    [Fact]
    public void Better_words_take_the_place_of_the_answer_they_were_offered_for_and_of_nothing_else()
    {
        var kept = new Dictionary<string, KeptAnswer>();
        foreach (var (asked, typed) in Naledi)
        {
            Assert.Contains(asked, _asks.Step().Question);
            if (_asks.Answer(typed) is { } k) kept[typed] = k;
        }

        // Help is offered for the headline, what was done in each job, the skills and the closing words: never for a fact.
        Assert.Equal(["Headline", "WorkDid", "WorkDid", "WorkDid", "Skills", "Summary"], kept.Values.Select(k => k.Place.Split(':')[0]));

        _asks.Reword(kept["Led 12 pickers and packers\nTrained new staff on the scanners and the forklift rules"], "Led a team of 12\nTrained new staff");
        _asks.Reword(kept["Operations manager, warehousing and distribution"], "Warehouse Operations Manager");
        _asks.About("skill");
        _asks.Answer("Power BI");                                                   // added since: not part of that answer
        _asks.Reword(kept.Values.Single(k => k.Place == "Skills"), "Team leadership, budgeting, SAP, Excel");

        var cv = _asks.Cv();
        Assert.Equal("Warehouse Operations Manager", cv.Headline);
        Assert.Equal(["Led a team of 12", "Trained new staff"], cv.Experience[1].Highlights);
        Assert.Equal("I cut stock losses from R1,200,000 to R480,000 a year", cv.Experience[0].Highlights[1]);
        Assert.Equal(["Power BI", "Team leadership", "Budgeting", "SAP", "Excel"], cv.Skills);
    }

    // What the brain answers: the newest job alone, and three skills in the advert's order.
    private static TailoringChoice Aimed(CareerProfile p)
    {
        long Skill(string name) => p.Skills.Single(s => s.Name == name).Id;
        return ProfileTailoring.Parse(
            $"WORK: {p.History[0].Id}\nSKILLS: {Skill("Health and safety")}, {Skill("SAP and Excel")}, {Skill("Disciplinary hearings")}\nWHY: They ask for audits first.", p);
    }

    [Fact]
    public void With_many_jobs_the_ones_that_do_not_count_are_left_out_and_never_the_latest()
    {
        var jobs = Enumerable.Range(1, 5).Select(i => new ProfileHistory("Job " + i, "Firm", Start: (2010 + 2 * i).ToString(), End: (2012 + 2 * i).ToString(), Id: i)).Reverse().ToList();
        // A SKILL WITH THE SAME NUMBER AS A JOB is another thing entirely: kept as one list of numbers, skill 4 put job 4 back.
        var p = CareerProfile.Empty with { History = jobs, Skills = [new ProfileSkill("Driving", Id: 4), new ProfileSkill("Packing", Id: 1)] };

        var cv = ProfileToCv.Render(p, new TailoringChoice([2], [4], null, ""));

        Assert.Equal(["Job 5", "Job 2"], cv.Experience.Select(e => e.Title));
        Assert.Equal(["Driving"], cv.Skills);
    }

    [Fact]
    public void Somebody_with_none_of_it_is_asked_once_and_still_gets_to_the_end()
    {
        // "Say skip if you worked for yourself" - and skip asked it again, for as long as anybody had patience.
        Interview(
        [
            ("full name", "My name is Sipho Dube."),
            ("number should an employer call", "skip"),
            ("email address", "Skip."),
            ("kind of work", "none"),
            ("Where do you live", "skip"),
            ("last work", "I sold fruit at the taxi rank"),
            ("Who was that for", "Skip."),
            ("when was that", "about two years, until last winter"),
            ("actually do there", "no"),
            ("before that", "No."),
            ("good at", "nothing"),
            ("licence or certificate", "No, thanks"),
            ("school or training", "none"),
            ("languages", "I speak isiZulu and English"),
            ("Who can an employer ask", "nobody"),
            ("Anything else", "no"),
        ]);

        Assert.True(_asks.Step().Done);
        Assert.Equal(
        [
            "Sipho Dube",
            "I sold fruit at the taxi rank",
            "EXPERIENCE",
            "I sold fruit at the taxi rank — Self-employed",
            "About two years, until last winter",
            "LANGUAGES",
            "isiZulu  •  English",
        ], Shown(_asks.Cv()));
    }

    [Fact]
    public void A_name_is_the_one_thing_it_goes_on_asking_for()
    {
        _asks.Answer("skip");
        Assert.Contains("full name", _asks.Step().Question);
    }

    [Fact]
    public void A_job_or_a_skill_can_be_added_after_the_interview_is_over()
    {
        TheInterviewIsOver();

        _asks.About("history");
        Assert.Equal("What other work have you done?", _asks.Step().Question);
        _asks.Answer("Packer");
        Assert.Contains("Who was that for", _asks.Step().Question);
        _asks.Answer("Highveld Cold Storage");
        _asks.Answer("2015 to 2016");
        _asks.Answer("Packed orders for export.");
        Assert.True(_asks.Step().Done);
        Assert.Equal("Packer", _asks.Cv().Experience[^1].Title);       // told last, and it is the oldest: the dates say where it goes

        _asks.About("skill");
        _asks.Answer("Excel dashboards, leading teams");
        Assert.Equal(1, _asks.Cv().Skills.Count(s => s.Equals("leading teams", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("Excel dashboards", _asks.Cv().Skills[^1]);

        // And changing their mind about adding one is not "I have none".
        _asks.About("certification");
        _asks.Answer("no");
        Assert.True(_asks.Step().Done);
        Assert.Equal(2, _asks.Cv().Certifications!.Count);
    }

    [Fact]
    public void Somebody_who_takes_every_job_out_and_starts_over_is_asked_for_the_earlier_ones_again()
    {
        TheInterviewIsOver();
        using (var store = new SqliteCareerStore(Path.Combine(_dir, "career.db")))
            foreach (var job in store.Load().History) store.Remove("history", job.Id);

        Assert.Contains("last work", _asks.Step().Question);
        _asks.Answer("Warehouse operations manager");
        _asks.Answer("Bluegum Distributors (Pty) Ltd");
        _asks.Answer("since 2023");
        _asks.Answer("I run two shifts.");
        Assert.Contains("before that", _asks.Step().Question);
    }

    [Fact]
    public void Somebody_who_takes_every_referee_out_and_starts_over_is_asked_for_a_second_one_again()
    {
        // ANGELDUST, 2026-12-18: her referees were taken out under You and she named one again. The "No." she had said to
        // "Is there somebody else?" about the old ones still stood, so nobody asked for a second.
        TheInterviewIsOver();
        using (var store = new SqliteCareerStore(Path.Combine(_dir, "career.db")))
            foreach (var person in store.Load().References) store.Remove("referee", person.Id);

        Assert.Contains("Who can an employer ask", _asks.Step().Question);
        _asks.Answer("Thandi Mokoena, my manager at Bluegum Distributors, 082 555 0188");
        Assert.Contains("somebody else", _asks.Step().Question);
        _asks.Answer("No.");
        Assert.True(_asks.Step().Done);
    }

    [Theory]
    [InlineData("I cut costs from R1,200,000 to R480,000, and kept every client.", "I cut costs from R1,200,000 to R480,000, and kept every client")]
    [InlineData("Ran the yard. Kept the books; paid the drivers", "Ran the yard|Kept the books|Paid the drivers")]
    [InlineData("- ran two shifts\n- trained 5 supervisors.\n2) wrote the rosters", "Ran two shifts|Trained 5 supervisors|Wrote the rosters")]
    [InlineData("I reported to Dr. Mokoena at Bluegum Ltd. and did e.g. the roster", "I reported to Dr. Mokoena at Bluegum Ltd. and did e.g. the roster")]
    [InlineData("Answered phones, helped customers and packed shelves", "Answered phones, helped customers and packed shelves")]
    public void What_was_done_is_cut_at_its_sentences_and_nowhere_else(string said, string bullets)
        => Assert.Equal(bullets.Split('|'), CareerAnswers.Sentences(said));

    [Theory]
    [InlineData("Excel, SAP, and Power BI", "Excel|SAP|Power BI")]
    [InlineData("Microsoft Office (Word, Excel, Outlook), health and safety", "Microsoft Office (Word, Excel, Outlook)|Health and safety")]
    [InlineData("driving and packing and cleaning", "Driving|Packing|Cleaning")]
    [InlineData("cash up to R5,000 a day", "Cash up to R5,000 a day")]
    public void Skills_are_cut_at_the_commas_between_them(string said, string skills)
        => Assert.Equal(skills.Split('|'), CareerAnswers.Things(said));

    [Theory]
    [InlineData("March 2022 until now", "March 2022 – Present")]
    [InlineData("Since 03/2022", "03/2022 – Present")]
    [InlineData("I started in 2021 and I'm still there.", "2021 – Present")]
    [InlineData("2019 - 2022", "2019 – 2022")]
    [InlineData("from 1 February 2018 till Sept 2020", "February 2018 – Sept 2020")]
    [InlineData("I was there from 2021 for two years", "I was there from 2021 for two years")]
    [InlineData("2017", "2017")]
    [InlineData("about two years, until last winter", "About two years, until last winter")]
    [InlineData("four years, still there", "Four years, still there")]
    public void Dates_read_as_dates_and_anything_else_as_it_was_said(string said, string printed)
    {
        var (start, end) = CareerAnswers.When(said);
        Assert.Equal(printed, new CvExperience("Job", "Firm", null, start, end, []).Period);
    }

    [Theory]
    [InlineData("BCom Logistics, University of Johannesburg, 2019, and Matric, Tembisa High, 2014", "BCom Logistics/University of Johannesburg/2019|Matric/Tembisa High/2014")]
    [InlineData("Matric in 2014 and a BCom in 2019", "Matric//2014|BCom//2019")]
    [InlineData("National Diploma in Logistics from a technikon in 2018", "National Diploma in Logistics/Technikon/2018")]
    [InlineData("BCom at UNISA, not finished", "BCom (not completed)/UNISA/")]
    [InlineData("Grade 11", "Grade 11//")]
    public void School_is_taken_apart_when_the_answer_says_how(string said, string entries)
    {
        var cv = ProfileToCv.Render(CareerProfile.Empty with { Education = CareerAnswers.Schooling(said) });
        Assert.Equal(entries.Split('|'), cv.Education.Select(e => $"{e.Qualification}/{e.Institution}/{e.EndDate}"));
    }

    [Theory]
    [InlineData("naledi.khumalo@example.com", "naledi.khumalo@example.com")]
    [InlineData("My email is Naledi dot Khumalo at example dot com.", "naledi.khumalo@example.com")]
    [InlineData("it's naledi@example.co.za", "naledi@example.co.za")]
    public void An_email_address_is_found_in_what_was_typed_or_dictated(string said, string address)
        => Assert.Equal(address, CareerAnswers.Email(said));

    [Theory]
    [InlineData("I cut stock losses from R1,200,000 to R480,000", "Cut stock losses from R1 200 000 to R480 000", true)]
    [InlineData("I cut stock losses from R1,200,000 to R480,000", "Reduced stock losses by 60%", false)]           // one it worked out itself
    [InlineData("I run two shifts with 34 people", "Managed two shifts and a team", false)]                          // and one it dropped
    [InlineData("I run two shifts with 34 people", "Managed two shifts of 34 people, saving R2 million", false)]     // and one it made up
    [InlineData("Trained new staff on the scanners and the forklift rules", "Trained new staff on the scanners and forklift rules.", false)]   // no change worth a tap
    [InlineData("I look after a budget of R9.5 million", "I manage a budget of R9.5 million", true)]
    public void Better_words_keep_every_figure_and_bring_none(string said, string offered, bool kept)
        => Assert.Equal(kept ? offered : null, SkillArticulation.Parse(offered, said));

    private CareerProfile Profile()
    {
        using var store = new SqliteCareerStore(Path.Combine(_dir, "career.db"));
        return store.Load();
    }

    private static List<string> Shown(CvDocument cv) =>
        ProfileToCv.Lines(cv).Where(l => l.Kind != CvLineKind.Gap).Select(l => l.Text).ToList();

    // ---- the page, read back out of the document it is printed from ----

    private static List<string> Printed(Mg.Document doc) =>
        doc.Sections.Cast<Mg.Section>().SelectMany(s => s.Elements.OfType<Mg.Paragraph>()).Select(p => Words(p.Elements)).ToList();

    private static string Words(Mg.ParagraphElements parts) => string.Concat(parts.Cast<Mg.DocumentObject>().Select(e => e switch
    {
        Mg.Text t => t.Content,
        Mg.FormattedText f => Words(f.Elements),
        Mg.Character { SymbolName: Mg.SymbolName.Blank } c => new string(' ', Math.Max(1, c.Count)),
        _ => "",
    }));
}
