# Changelog — CircleAI

All notable changes to the CircleAI runtime are documented here. The format
is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [3.9.4] — 2026-12-22 — **It sees on a cheap phone, writes your CV, and stops filling the phone**

Since 3.9.3 the P30 Lite describes a photo with its own brain, Circle AI writes a CV and a cover letter that are ready to
send, the app can install its own service from our release, and the service tidies the phone while it runs. On the P30
the first tidy removed a half-written 4.66 GB file that had stopped growing five days before, and the phone went from
1.7 GB free to 4.9 GB.

### Added — pictures on a cheap phone

- **The brain's own eyes:** phones fetch the 2B's picture file (365 MB) with the brain, in place of SmolVLM, which failed
  on every picture on the P30. With the brain on the phone, the 10 GB free-space rule is waived for that one file, which
  must still leave 0.5 GB free. A brain that loaded before its file arrived starts seeing without a restart, and SmolVLM
  is removed once the brain has loaded and its file is there.
- **Looking at a picture on ARM:** the picture model multiplies 128 bits at a time and attends four by four, and a
  picture's tokens go into the brain in batches. When the file opens, the fast path is checked against plain sums, and
  plain sums are used if they differ. On the P30 the owner's first photo took 55 s, 31 s of it looking; after the faster
  kernels a smaller picture took 26 s, 12 s of it looking.
- **A photo is not cut off while it is looked at:** each layer counts as progress, so the two-minute limit on an ask that
  makes none no longer ends it, and a stop lands between two layers.

### Added — a CV and a cover letter

- **The questions an employer wants answered:** an email address, earlier jobs (up to five) and referees (up to three).
  A skipped question or a "no" is remembered and not asked again; only the name is asked for until it is given.
- **Your own words, kept whole:** Next keeps the answer as it was said and brings the next question at once. Dates are read
  as dates, a school answer is split into qualification, institution and year, and a dictated email address ("at … dot
  com") is understood. On AngelDust 26 answers in a row went through without one wait for the brain.
- **A clearer way to say it, later:** a suggestion arrives under the question after the answer is kept, one to three
  minutes later on AngelDust, with "Keep mine" and "Use this". A suggestion that loses or adds a figure is dropped.
- **The page that is sent is the page on the screen:** a skills cloud, largest for what the CV shows most (on a CV aimed at
  a job, what the advert asks for), and references, on the screen and in the PDF.
- **Aimed at a job advert:** a first version from the advert's own words comes at once, and the brain's reading replaces it
  when it is ready (about three minutes on AngelDust). A skill the advert names is never dropped.
- **A cover letter:** written at once from the person's own facts, and theirs to change. "Word it better" offers new words
  paragraph by paragraph, keeping every figure, and changes made meanwhile are not written over. "Send CV and letter"
  shares both PDFs at once.
- **Saved where you can find it:** CV-<name>.pdf, CV-<name>-<job>.pdf and Cover-Letter-<name>-<job>.pdf open in the share
  sheet and are listed under Settings > Documents.
- **More later:** every section of You has "Add another", which opens the interview at that section; You shows the email
  address and the referees.

### Added — the app installs its own service

- **No service, no dead end:** on a phone without Circle AI Service the app finds it in our latest release and offers it
  with its size, for the phone's own processor (64-bit or 32-bit). One press downloads it with a percentage and a Stop
  button, carries on after a broken connection, checks the file's SHA-256 against the release's list and that it is
  signed with the app's own key, and hands it to Android's own installer. The app comes back by itself afterwards. Home's
  circle says "It needs its brain first", and pressing it does the same.
- **One question at a time on a new phone:** the microphone question waits until the lock's question is answered, and
  coming back from Android's installer is not taken for turning the lock down.

### Added — elsewhere

- **Find has a tile** in Services, beside "Look it up".
- **Web search writes one line to the log for each search:** the kind of reply, its status and its time, never what was
  asked or found.

### Changed

- **Home's circle is sized by the screen:** four fifths of its width, and never taller than two fifths of its height. On
  the P30 and AngelDust it went from 581 px and 508 px to about 834 px, 77% of the width.
- **The CV's chores are work, not questions:** they go to the brain without showing in Chat, without a shortcut answer,
  without being cut to an answer's length, and without the conversation, so each one reads 150 to 215 tokens where nine
  in a row had grown to 2,721.
- **The Windows service's file and product version** follow its version: 3.9.3's files said 1.1.0.0 for 1.2.0.
- **For developers:** `IBrain.WorkAsync`; a work flag on asks (`AskSubmission.Work`, and a `work` column in asks.db that an
  older file is given when it opens); a `Forget` verb on the link, for our own app past the device lock; `CareerInterviewer`;
  `ProfileToCv.Render(profile, ids)` is obsolete. `SubmitAskAsync` and `AskDurablyAsync` take `work` before the
  cancellation token, and `VisionTower.Load` and `Encode` take new optional parameters, so code built against 3.9.3 has to
  be built again. The release script writes SHA256SUMS, which is how the app finds the service.

### Deprecated

- **.NET 9:** 3.9.4 is the last release that targets it. From 3.9.5 CircleAI targets .NET 10 only.

### Security

- **MailKit 4.18.2,** from 4.7.1.1: a STARTTLS injection (GHSA-9j88-vvj5-vhgr). It brings MimeKit 4.18.2, for a CRLF
  injection (GHSA-g7hc-96xr-gvvx), and System.Security.Cryptography.Pkcs 10.0.13 in place of 8.0.1, for two denials of
  service (GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7).
- **Microsoft.Bcl.Cryptography 10.0.16 on .NET 9,** in place of the 10.0.13 that Pkcs brings there: a denial of service
  (GHSA-jhxf-6qff-p2jg).
- **The sample's Microsoft.AspNetCore.Components.Web 10.0.16,** from 10.0.9: a denial of service in
  Microsoft.Extensions.Validation (GHSA-rqwp-67g9-2w53).

### Fixed

- **The phone filled up and nothing tidied it:** housekeeping ran only when the service started, never weighed free space,
  and never looked at the brain's working files. It now runs a minute after a download lands, every hour while the phone
  is idle before anything is fetched, and every hour while the phone has less than a tenth free. The working files of a
  brain no slot runs go, and so does a half-written copy that has not grown for an hour, even for a brain in use. That is
  the P30's 4.66 GB above.
- **A brain that never finishes loading kept trying:** after the watchdog ended a load, the next try came 5 s later, and
  never more than 5 minutes later. The wait now grows to 30 s, 2 minutes, 10, 30 and an hour. A brain that has never
  finished a load on the phone is refused after five stopped loads in a row, removed, and not fetched again, as long as
  another brain there answers.
- **AngelDust deleted its 4B and fetched it again, over and over:** housekeeping took the floor's brain because the deep
  slot's 9B is better, and setup fetched it back, 950 MB a time. Housekeeping now keeps whatever either slot would pick.
- **A brain whose working files were emptied under it stopped answering:** on a 98% full AngelDust the 9B's 1.3 GB file
  went from the cache, and every question was told "Part of my brain needs repairing. I'm fixing it" while nothing fixed
  it. The next question is now answered from the model's own file while the store is written again; on AngelDust both
  stores were written again with no row differing, and the answer ended as it should.
- **A letter waited for a big brain that was still loading:** 2 min 39 s, against 12 s on the small one. Background work
  goes to the big brain only when it is ready, or on its way and has answered on this phone before.
- **Setup filled the phone:** it fetched every extra that fitted on its own, and AngelDust went from 12.5 GB free to 3.5 GB
  in 40 minutes. The extras come only while together they leave 10 GB free, or a tenth of a smaller phone; the brain, the
  ears, the wake word and the English voice always come.
- **Forget me forgot the profile alone** and said everything was gone (3.9.1 to 3.9.3). It now also deletes the CV and
  letter files, the words of every recording and their index, the chat and the draft on the screen, and pictures and sound
  on their way, and has the service forget what it was told, its questions, the pictures and recordings it was sent, and
  how you say your words. Whatever could not be deleted is named, and the button stays. Settings and logs stay.
- **The keyboard hid the chat box on Android 16:** the window makes room for the keyboard now, and the bottom menu steps
  aside while you type.
- **"Say it" never listened where the microphone had not been allowed,** and said "I did not catch that." The circle, "Say
  it" and recordings bring up Android's own question first, and a refusal says "Not allowed. It can still be typed to."
- **The ears heard commands as names:** every listen was primed with a meeting's list of names, so "Search my memory" came
  out as "Sechwa, Minari." A spoken turn is primed with what people say to an assistant: of 56 recorded commands, 52 open
  their screen, against 46.
- **A voice command Whisper heard as a loop did not open its screen:** a word or phrase said over and over is kept once.
- **"Draft a document" offered help instead of the document** for a request such as "A short letter to my landlord about a
  broken tap". The brain is told to write it out in full: 8 of 8 everyday requests were written, against 3.
- **"Help me plan a trip" thought for a minute and then asked where to.** With no place or dates in it, it is asked "Where
  do you want to go, and when?" at once.
- **"How do you say good morning in French?" thought for 31 s first:** "How do you say…" and short requests to plan
  something no longer make the brain think first.
- **A picture the old picture model could not read was answered "Could you ask me again?"** Asking again cannot help, and
  it now says "I can't read pictures on this phone yet, so I won't guess what's in this one."
- **The search model held 416 to 459 MB for as long as the service ran.** It lets go after three quiet minutes, as the
  brain does.
- **A half-written optimised copy of a voice or of the search model stayed broken:** a copy is written under another name
  and renamed when it is whole.
- **A Wolverine tab's count was squeezed** by a long tab name.

### Known limits

- 3.9.3's limits still hold, except pictures on the P30: timers, alarms, reminders, music and calls are not there yet,
  and it says so; the voice is a small model and sounds it; the live ears are English only and side-loaded; on a very
  hot watch there can be room for one sentence only; and on Android 15 and later Android ends the service after six
  hours when it runs without the microphone.
- On the P30 the 27B still tries to load once an hour and never finishes. It loaded once in November, to build its index,
  so the rule that refuses a brain that never finishes loading does not reach it. Its first try after the tidy wrote
  2.8 GB of a new working file before it was stopped; that file goes at the first tidy after it has not grown for an hour.
- "Write my CV in" is stored and used by nothing: the CV, the letter and their PDFs are in English.
- On a phone where the big brain writes slowly, "Word it better" takes minutes: 5 min 19 s on AngelDust.
- A suggestion can put a current job in the past tense ("I managed two shifts"); "Keep mine" keeps the person's words.
- A download of the service waits for as long as a connection stays open without sending; Stop ends it. The downloaded
  file stays in the app's cache after the install. "This phone can't reach our download page" is also what it says when
  the release has no file for the phone.
- On the web version, Forget me deletes the profile only.

## [3.9.3] — 2026-12-16 — **A C# engine of our own, and an assistant you can talk to on a cheap phone**

Since 3.9.2 CircleAI has its own language model engine, written in C#, and the spoken assistant on top of
it runs on a P30 Lite: the first sound after a question went from 71 s to about 2.6 s, and the answer
holds the thread of the conversation.

### Added — the C# engine (`ModelEngine.Managed`)

- **Runs a model with no native code on the engine path:** a GGUF reader, a byte-level BPE tokenizer, the
  model's own chat template rendered byte for byte, the qwen35 network, the Hadamard rotation, PTQ1_0 and
  PQ2_0 kernels, the card's sampling profiles. Held to the pinned fork: 384 of 384 greedy tokens, 205 of
  205 tokenizer texts.
- **The Bonsai 2 fleet** through `IChatGenerator`, with lossless MTP speculative decoding on the files
  that carry a head.
- **Sight:** the 2B can describe a picture when its vision tower is beside it. Phones do not fetch the tower yet.
- **Tool calls** in Qwen3.5's own form, held to each tool's signature while they are written.
- **An effort router:** how hard to think, per question, learned per device.
- **Translation** through the device's own brain.
- **TurboQuant working memory** with its second stage, and primed starts kept on disk.

### Added — it runs itself

- **Chooses its own brain** from what the device can do, through one factory.
- **Wolverine on the device,** with an outbox to WolverineAPI, and one log for every process.
- **Every brain on by default:** one setup board for every download, primed before it says Ready, and a
  balance that steps down under pressure.
- **The person's settings** over the link: each ability on or off, and what it can do right now.

### Added — elsewhere

- Search by meaning, where the phone has about 1,3 GB of memory free, and a memory store scored on its compressed
  codes.
- Domain packs, and who said what in a transcribed recording.
- A Kokoro Italian voice.
- A selector that chooses transports by the stated cascade.
- Both engines for 32-bit Windows, and GGUF on armeabi-v7a.

### Added — the spoken assistant

- **Speed on the P30 Lite:** eight tokens read at a time through lookup-table kernels, the rest of the
  network vectorised and spread over every core. About 5,5 tokens a second written beside the voice,
  from about 2.
- **Ears that work while you talk:** Moonshine streaming, and the brain starts on settled words before
  the microphone closes.
- **Full speed with the app off the screen,** through a private MIDI device, and the screen lit for a
  turn from dark.
- **One kept conversation:** a spoken talk stays in the brain's state and only the new turn is read, so
  nothing said is cut to fit a re-read.
- **A conversation, not a string of wakes:** carry on for four seconds with no name and no hello, and
  talk over it to stop it. The hello varies.
- **Room to talk:** a pause of up to 1,7 s, longer when the words stop on one that cannot end a sentence,
  and 40 s in one go. A loud room ends a turn when the words stop.
- `SpokenTurnClock` times every turn from the last word to the first sound; `ClipCapture` puts a recording
  in the microphone's place; `tools/spoken-bar` holds the scripts, recordings' maker, driver and scoring.

### Added — Transcribe and Translate

- **Words while they are still being said:** Transcribe put nothing on the screen until a piece of speech had
  ended, so on the P30 the first words came 21 s after Start and 23 s of commentary only at Stop. The piece
  being said now shows as it grows - from the service's live ears where it has them for the language, and
  otherwise by reading the piece again every 3 s, one reading at a time. The first words came about 6 s after
  Start.
- **The service's live ears over the link** (`LinkAudioVerb.Hear`, audio wire version 3): an app feeds them as
  it records and reads the words so far. A service with none for the language says so, an older one refuses the
  verb, and the app reads its pieces as before.
- **What the ears heard, written down only on purpose:** with the capture-dump marker present the recogniser
  writes the words of every piece and read-back to the log (`stt heard (en, p=0.67): "…"`), in numbered parts
  when long. Off by default, because the listening is not kept.
- **Translate across the language barrier:** typing, sending and the empty box are pictures rather than English
  words, every language is named in its own script as well ("Japanese / 日本語"), and each side sees the other
  side's language in its own words. Home's "Or type instead" is a picture too.
- **An ask's outcome stays on the device:** the service writes each ask's lines (accepted, how it ended, its
  timing) to its own log file as well as logcat, which drops the busiest app's lines first. None of them holds
  what was asked or answered.

### Changed

- **The 64-bit service APK runs on CoreCLR,** which the speed depends on. The build warns (XA1040) that it
  is experimental on Android. The 32-bit APK stays on Mono.
- **Intel ABIs are gone** from both Android APKs.
- **Whisper is not held ready** when the live ears hear: a second recogniser is what the phone kills the
  service for.

### Fixed

- A sentence with no sound in it condemned a working voice until the process ended, and every answer
  after it was silent: 350 failed renders in one run. Code and tool calls are no longer read out, and sums
  are said in words.
- A spoken turn was offered tools it had no way to run, and said the call.
- One word in common put a skill's notes in front of a question: 11,7 s of reading at the median, and the
  answer's undoing. A spoken turn now takes one skill two of its words name, and a moment's worth of it.
- What the assistant cannot do it now says it cannot, instead of answering something else.
- "What day does Christmas fall on?" got today's date; a correction such as "No, I meant eight times nine"
  reached the brain instead of the sum; "Stop." got a paragraph.
- **Answers on a watch:** on a Pixel Watch 3 (32-bit, the 2B on scalar C#, about 2,5 s a token) a tool turn was
  handed 618 tokens of tool schemas and stopped 48 tokens in, and "explain rain" drew a skill on money. Now a turn
  takes only the tools it can read in time, every step of progress moves the deadline and an answer has an
  8-minute end, notes and answers are sized to the speeds the device measured with a quarter of the writing time
  spare, a tool's result is cut to what fits (291 tokens to 75 on the watch), "explain" and "how does X work" no
  longer pick skills by those words, and a retried ask runs no tool twice.
- **Heat costs neither the conversation nor the answer:** a hot device keeps the brain it has loaded. Loading it
  again with a smaller working memory took 41 s on a hot watch and made it no faster. A brain loaded while the
  device is hot converts its primed start to 2 bits instead of reading it again (609 tokens in 1,2 s). An answer
  running out of time ends on the sentence it has finished: on the watch that was 78 s before its end, where it
  used to be cut mid-word and the half sentence dropped.
- **A quoted title's question ended the answer:** on the watch an answer running out of time ended at
  `...titled "Do Lions Actually Purr?`. The "?" was the title's, so the quote never closed and the question was
  never answered. A stop inside a quote or a bracket still open no longer ends the answer's sentence. A cut answer
  ends on its last whole sentence outside every quote and bracket. With none, an answer cut inside a quote ends on
  the last stop inside it, with the quote closed; one with nothing left open stays as it is.
- **An answer after a tool call ended half a sentence long:** the call and the answer shared one record of how the
  turn ended, and the call's "eos" was kept. So an answer cut at its length went out as finished and was never
  brought back to its last whole sentence. On the watch it stopped at "it's not clear if this". Each pass now says
  how it ended.
- **Web search said nothing was found when the search service had shown a bot check:** now and then DuckDuckGo
  answers with its bot check (status 202) instead of results. Any 2xx was read as a results page, so the check came
  back as "No results found" and the answer said the web knew nothing. That happened to both of StarDust's searches
  on 14 December, and to 2 of 8 tries from a PC. A check is now asked again after a second, and a second check is
  said for what it is.
- **Carry on in Transcribe erased everything said before it:** each part's read-back now adds a line. On the P30
  a 42-character first part was lost behind a 240-character second one.
- **Pieces of a Transcribe session were refused on their way to the service:** Android holds about 1 MB for
  everything in flight to one process, and a 25 s piece (800 KB) or a 20,7 s reading (663 KB) did not always
  fit, so their words never reached the screen. The app now cuts its pieces at 10 s and sends one reading at a
  time; the closing pass still reads the whole recording, as a file.
- **The session's log line gave the read-back's length as the live text's:** it is measured before the
  read-back replaces it.
- **A spoken answer held at the device lock was silent:** the voice asks for the lock and waits up to 90 s for it.
- **A refusal at the device lock was taken for what the person had said:** an audio reply carries its typed
  reason, so the app raises the lock instead of asking the brain "Open Circle AI and confirm it's you to
  continue."
- **A Japanese voice spoke English:** the brain is told the language it translates into in that language's own
  words as well ("Japanese (日本語)").
- **Transcribe wrote down the phone's own voice:** a translation still being said when a session started went
  into the meeting. A session now leaves out whatever the phone is saying.
- **An answer on a hot device ran out of time:** it was planned at the speed the device had while it was cooler. A
  hot watch holds its processor to 80% of its speed, or to half, and every answer is now planned at the speed
  allowed at that moment. A search result there is no time to read is left out, and the answer comes from what the
  model knows. Asked at 43 °C, the watch answered in 435 to 452 s.
- **A question asked of a watch from cold ran out of time:** the model's layers are now asked of the storage ahead
  of their turn. A question that needs a web search was answered from cold in 392 to 448 s, four times out of four,
  where both earlier tries had failed.
- **An answer could begin with the model's own working-out:** a question that used up its thinking time had its
  thought finished in the answer. The thought is now closed with the words the model's makers publish for that, and
  the answer comes from what was thought so far. Of 15 questions cut off in mid-thought, 5 had working-out in their
  answers before and none has now; on the P30, 5 of 5 were clean.
- **Answers crawled after a pause:** after three quiet minutes the brain let go of its 368 MB, but its process kept
  it, so on the P30 the next question found too little memory and read the model from storage for every word (about
  0,5 tokens a second instead of 7 to 9). The memory goes back to the phone at once now, and every turn looks again
  whether the model fits.
- **The newest message in Chat was off the screen** once the conversation was longer than the screen. It stays in
  view now.
- **Leaving Chat lost the conversation** and any answer still on its way. Both are there when you come back.
- **"Draft a document" was always refused where the big brain cannot load,** as on the P30. The small brain writes
  it now (a short letter in 9 s), and the whole draft can be read beside a long conversation.
- **A Services tile hid the question from the service:** the tile's own text was put in front of it, so "I have a
  health question" took 75 s on the P30. It is answered at once now, and "Play a game with me" is no longer told "I
  can't play music yet".
- **A web search could carry what the assistant remembers about you:** it was given everything put in front of the
  question. It looks up only the question now, and a result no longer ends in the middle of a word.
- **Being locked was a dead end inside the app:** a picture, a draft or a question about the weather, news or
  battery that was held at the device lock printed "Open Circle AI and confirm it's you" inside Circle AI. They ask
  for the lock and carry on by themselves now, and an answer held halfway does the same.
- **The unlock sheet could not be closed on Android 10:** it came straight back. Closing it leaves the app now, and
  the app asks again the next time it is opened.
- **Transcribe lost its words:** a meeting taken down live was not kept, and leaving the screen emptied it. It is
  kept on the phone now, and the words stay on the screen until you press Clear.
- **Find could bring the whole phone down:** searching by meaning opens a 428 MB model, and nothing looked whether
  the phone had room for it. On the P30 one search ended about twenty apps, and the assistant itself for three
  minutes. Where there isn't the room, Find searches by words now.
- **Transcribe and Translate gave no sign they were working:** Transcribe says "Listening…" until the first words
  come, and Translate shows its waiting dots for every sentence, not only the first.
- **The same sentence could be translated differently each time:** translation now takes the likeliest words. Into
  Japanese, 6 of 8 everyday sentences kept their meaning that way, against 12 of 24 before.
- **The language search lost letters** when they were typed quickly: "Italian" became "talian".
- **Wolverine showed program code on two of its tabs** and pushed the fourth off the screen, and its self-heal check
  gave no sign it was running. The tabs show their counts now, and the check says "Checking…" and then what came of
  it.
- **Chat stayed on "Getting ready"** when it was opened while the brain was loading, and a picture that could not be
  read left its answer waiting for ever.
- **Failures are said the same way on every screen,** a full phone among them.
- **Read a picture, Find, Music, sending the app to somebody and Chat's three examples had no styling.** One of
  those examples, the weather, was something it cannot answer, and it has been replaced.
- **Two Services tiles opened the wrong screen:** Interpret opens Translate now, and Read a picture opens its own
  screen.

### Known limits

- Timers, alarms, reminders, music and calls are not there yet, and it says so.
- The voice is a small model and sounds it.
- The live ears are English only, and their model is not in the catalogue yet: it is side-loaded.
- Pictures do not work on the P30 yet: the model it uses for them, SmolVLM, fails on every one.
- On a very hot watch there can be room for one sentence only, and it may say no more than that the search result
  could not be read.
- On Android 15 and later, Android ends the service after six hours when it runs without the microphone, as it does
  on a watch. 3.9.2 does the same.

## [3.9.2] — 2026-10-25 — **A publish says what it cannot do, and Wolverine says green or red**

### Fixed — a RID-specific desktop publish shipped every other platform's natives

The `win-x86` and `win-x64` publishes came out at 231.5 MB and 233.4 MB with an
*identical* `runtimes/` tree: 14 RIDs, android-arm64's 46 MB `libllama.so`, both
macOS dylibs, the iOS static bridge, the whole Linux set. None of it can load in
a Windows process.

The x86 one is why it mattered. It shipped `runtimes/win-x64/native/MNN.dll` —
8.3 MB of 64-bit code under exactly the name the resolver probes for — so anyone
debugging that service would have found `MNN.dll` sitting precisely where it
belongs and drawn the wrong conclusion.

```
win-x86   231.5 MB, 173 files  ->  45.6 MB, 93 files
win-x64   233.4 MB, 173 files  ->  57.3 MB, 96 files
```

80 files dropped from the x86 publish, all under `runtimes/`, none outside it,
nothing added, managed set unchanged. The trim is **publish-only**: `bin/` still
gets every RID so the test legs keep the host native they P/Invoke, and `pack`
still puts all 14 in the package.

### Added — `CIRCLEAI013`, a publish with no engine for its own RID says so

The build exited 0 with no warning of any kind on a 231 MB service whose first
model load was always going to fail. `CIRCLEAI013` checks the tree for the
publish RID's own bridge rather than a hardcoded RID list, so it extinguishes
itself the day a `win-x86` MNN exists. A warning and not an error: a 32-bit
publish is still wanted for the half of the service that is not inference.

### Added — `CIRCLEAI014`, an APK is checked on every ABI it declares

`CIRCLEAI001`/`003`/`004` each name a file, which is the right shape — but all
three name it under `android-arm64`, and an APK declares two RIDs. On a
`-p:CircleAIAbi=32` build those three interrogated a folder that build does not
ship and passed for a reason with nothing to do with the APK being produced.

Measured on the 3.9.2 artefacts:

```
lib/armeabi-v7a/   libMNN.so + libmnnbridge.so + 8 more   complete
lib/x86/           libwhisper + libonnxruntime, NO MNN
lib/arm64-v8a/     libMNN.so + libmnnbridge.so + 8 more   complete
lib/x86_64/        NO MNN
```

`CIRCLEAI014` walks `$(RuntimeIdentifiers)` and names every declared ABI with no
`libMNN.so`, so each build is checked against its own ABIs and the arm half is
positively confirmed rather than assumed. `android-x86` also had no
`AndroidNativeLibrary` line at all — Whisper registered x86 and MNN did not —
so a 32-bit APK could never have picked up a 32-bit MNN even if one were built.
That line now exists.

### Fixed — the guard that was meant to stop a library lying about an APK could never fire

It read `OutputType == 'Exe'`. Measured with `-getProperty` at
`net10.0-android`, `OutputType` is `Library` for the APK head **and** for the
library, so it cannot tell them apart and is never `Exe` at all.

```
CircleAIService.csproj   OutputType=Library   AndroidApplication=true
CircleAI.csproj          OutputType=Library   AndroidApplication=false
```

`AndroidApplication` is the discriminator. A condition that cannot be met reads
like coverage.

### Fixed — a 32-bit process was told to install the 64-bit redistributable

`MnnNativeDiagnostics` recommended the x64 Visual C++ redistributable regardless
of process bitness. That can never work: the architecture is the cause, not a
missing CRT. It now says there is no 32-bit MNN to load, and if a `win-x64`
`MNN.dll` is sitting beside the process it says explicitly that its presence
means nothing.

### Fixed — `native/mnn-bridge/build-windows.ps1` could not fail

It wrote to `src/CircleAI.Inference/`, dead since that folder became
`src/CircleAI/Inference/` at 3.8.1, and its `Resolve-Path ?? New-Item` fallback
meant a missing destination was created rather than reported: it made an orphan
directory, copied two DLLs into it, printed `Build complete`, and left the tree
with no native at all. Same shape as the Android glob that matched nothing after
the same move. It now resolves the parent and throws if the layout moved again,
and reads the PE machine type of what it staged instead of trusting `-A`.

The bridge's `CMakeLists.txt` also hardcoded `lib/x64/Release/Dynamic/MD`, so a
`-A Win32` build would have silently linked the 64-bit import library. Driven by
`CMAKE_SIZEOF_VOID_P` now, with `MNN_WIN_ARCH` as the override.

### Added — `SelfHeal.Status()`, so Wolverine reports without anything having to fail

Every other line `SelfHeal` wrote was written *by* a failure, so a device that
had never tripped produced no Wolverine output at all — indistinguishable from
Wolverine not being wired. Proving it worked meant breaking something on purpose.

- **Every switch, every time.** Reporting only the off-list gives an empty status
  on a healthy device, which reads exactly like a status that could not be taken.
  A switch that never tripped is listed, explicitly green, and the count in the
  line is what tells a reader the reading ran at all.
- **Amber is the honest middle.** A switch that tripped, waited out its window
  and is back on has not been proven — nothing has run through it. Green loses
  the history; red cries wolf.
- **The startup reading hangs off `LoadAsync`'s continuation, not the call.**
  `LoadAsync` is fire-and-forget and is what restores switches an earlier run
  turned off, so a reading taken on the call line would report green on a device
  holding a week-long trip.

Read off a P30 with no staged failure:

```
I CircleAI.Heal: WOLVERINE GREEN - all 5 switches on, none has ever tripped here
```

### Known limitations

- **`win-x86` cannot infer.** Alibaba publishes no 32-bit Windows MNN bundle in
  any release — 3.3.0 through 3.6.1, every Windows asset is `windows_x64` — and
  MNN's source is not vendored here. `build-windows.ps1` has the hook for the day
  it is built (`-Platform Win32 -MnnRoot`). There is no memory wall:
  `Qwen3.5-0.8B-MNN` is 522 MB on disk with a 770 MB hint.
- **The APKs' x86 ABIs cannot infer either**, for the same reason, and no MNN
  prebuilt for Android x86 exists in this tree. Emulator-only: no physical device
  in the roster is x86.
- **`SelfHeal.Report` still has no door.** The status reaches logcat, not a
  developer. WolverineAPI's `/api/errors` is `ServiceActorOnly`, so a phone holds
  no credential it may use.
- **The full test suite has not been run against this tree.** Fifteen of 31
  per-TFM runs completed green (514 passed, 0 failed) before the run was stopped.

### Verified on hardware

A P30 (`MAR-LX1M`), abilist `arm64-v8a,armeabi-v7a,armeabi`, from the released
files. One handset proves both pairs:

```
armeabi-v7a   brain ready 30647 ms   gen total 11775 ms
arm64-v8a     brain ready 16777 ms   gen total  2860 ms
```

armeabi-v7a is 1.8× slower to load and 4.1× slower to generate on the same
hardware with the same model. `firstInstallTime` never moved across four
installs, so the model store survived all of them.

---

## [3.9.1] — 2026-10-21 — **One package: everything it is, on every platform it runs on**

### Changed — three packages folded into one

- **`CircleAI.Maui` is inside `CircleAI`**: the always-on listener, audio and
  camera capture, push notifications, location, the health board and the device
  context, on Android, iOS, Mac Catalyst and Windows, with headless versions on
  desktop net9.0 and net10.0.
- **The inference server and the `memory` command are inside it too** —
  `InferenceServerHost.RunAsync(args)` and `MemoryCli.RunAsync(args)`. The
  server's deployment files (Dockerfile, systemd unit, Windows service script,
  appsettings) ride in the package under `server/`.
- `CircleAI.Maui`, `CircleAI.Inference.Server` and `CircleAI.Tools.Memory` are no
  longer published. Reference `CircleAI`.

### Fixed — iPhone and Mac apps could not build against CircleAI

Apple apps resolved the desktop build, which carries ASP.NET Core, and there is
no ASP.NET Core for iOS or Mac Catalyst — so they failed exactly the way 3.8.0
failed every Android app. They now get their own builds, without the server code.

### Fixed — photos on Windows, Mac and Linux

JPEG and WebP decode through each platform's own codec now: the Windows Imaging
Component, Apple's ImageIO, and the distribution's libjpeg-turbo and libwebp.
The Windows service had a vision model and could not read a single photo. WebP on
Windows uses Microsoft's free WebP Image Extensions, which most installs carry;
`ImageDecoder.IsWebPSupported` says whether this machine has it.

### Fixed — speech recognition for apps that use the package

An app referencing the CircleAI package got Whisper's managed wrapper but not its
engine, so speech recognition failed on first use. It gets `libwhisper` now.
iOS-simulator and Mac Catalyst builds no longer receive iPhone-only engine
binaries that cannot link.

### Fixed — one SQLite

An unused dependency, `sqlite-net-pcl`, pulled a second SQLite stack into every
app, including a second copy of the native library in every APK. It is gone.

### Changed — the Windows service

- Chooses its model by the machine alone.
- Gives the brain the same notes as the phone. "How do I plant maize?" now
  answers "between October and December when the rains become steady".
- On a cold start from a hard disk, the 4B model takes about three and a half
  minutes to load before the service starts listening.

### Fixed — the always-on microphone service

It registers itself in apps again, as it did in `CircleAI.Maui`, and checks the
foreground-service permissions before starting, so a missing permission is logged
instead of Android killing the app.

### Tested

- Every test project on net9.0 and net10.0: the main suite **4,895 per
  framework**, the UI suite 380. `CircleAI.DeviceTests` compiles for Android.
- The package carries six frameworks. A Windows app referencing it gets Whisper's
  and MNN's natives; an iOS-simulator app gets no iPhone-device binaries.
- On a Huawei P30: the 28 recorded questions, 28/28, on these APKs.
- The Windows EXE on a PC with Qwen3.5-4B: maize, meals, arithmetic and a garbled
  question, all answered correctly from its notes.
- **Not run:** the iOS, Mac Catalyst and Linux code paths. Compiled and packaged,
  but there is no such device here.

### Released

versionCode 60. `CircleAIService-3.9.1-vc60.apk`, `CircleAI-3.9.1-vc60.apk`,
`CircleAIService-Windows-3.9.1-win-x64.exe`, and `CircleAI` 3.9.1 on nuget.org
and GitHub Packages.

---

## [3.9.0] — 2026-10-21 — **The same question gets the same right answer**

On a Huawei P30 running Qwen3.5-0.8B, all 28 recorded questions come back right —
and word for word the same, run after run.

### Fixed — one prompt, two answers

The maize question, byte for byte the same prompt, was answered "late October or
November" in one session and "late autumn" or "September" in the next:
temperature 0.2 and top-k 10 deciding a near-tie. The Qwen3.5 and Qwen3.6 entries
now use MNN's `penalty` sampler — a 1.1 repetition penalty, then greedy.

Pure greedy was measured first: as deterministic, but it looped on 2 of 8 long
typed answers. Penalty-then-greedy looped on none and kept the spoken set at
28/28.

### Fixed — what the model is handed

- The maize note said "in spring, about October to December" and came back as
  winter, September or autumn. It now says the months, in the maize section too.
- A skill's description no longer rides along as a fact ("…feeding babies safely"
  came back as "while ensuring safety").
- A second skill goes in only if it is about the question's subject, and the
  subject is the word the matched skills are about.
- A capability keeps its `Status: planned — Do NOT claim` line.
- The answer guard strips more ways of naming the notes ("as established by the
  facts", "the information you provided") and checks for a bare "Yes." or "No."
  after stripping.
- Calendar facts, capitals and jokes are answered from data; "Remember that…" is
  written down and asked back.

### Fixed — the sample app is thin again

The .NET for Android SDK globs every `.so` under a project into the library's
`.aar`. Once the natives moved into `src/CircleAI` at 3.8.1, MNN, llama, whisper,
espeak and turbovec rode into every app that references the library. The sample
app is 70 MB now (89 MB in 3.8.1) and carries no inference engine; the service
keeps all 160 of its natives.

### Fixed — a model the product may not ship

On first run a desktop would have fetched Qwen2.5-VL-3B (2.7 GB) for vision. Its
weights are under the Qwen Research licence upstream — non-commercial — though
the MNN copy's card says Apache-2.0. It is retired; vision is SmolVLM-256M
(Apache-2.0), as on phones. Licences are recorded for the brains and the other
models a plan can pick, and a test holds them to the product's own licence gate.

### Fixed — a skills update that could never reach a phone

The shipped skills database was unpacked into a folder named after its byte
length. A SQLite file is whole pages, so an edit that kept the size would never
have replaced a phone's old copy. The folder is named by a hash of the content
now.

### Security — developer test switches need an armed broadcast

The switches in the service's shared-storage folder (prompt dump, notes wording,
sampler, question lists) count only while armed by an adb broadcast holding
`android.permission.DUMP`. On Android 10 other apps can write to that folder.

### Added — one service every app shares

Durable questions, a supervised brain, checked answers; a question the brain dies
under is asked again. Also in this release: the models download themselves from
first run; the assessed catalogue decides which brain fits; the GGUF engine
(`libllamabridge` and its dependency chain) is bundled; the vision stack gets a
way in, and ImageSharp is gone from it; voice wiring comes off the service's main
thread; the Windows service consumes the package like everything else does.

### Tested

- Every test project on net9.0 and net10.0 — the main suite **4,877 per
  framework**, the UI suite 380 — and `CircleAI.DeviceTests` compiles for Android.
- On a Huawei P30, the 28 recorded questions 28/28 on these APKs.
- The Windows EXE was started on a PC with no model on it: it served, answered
  what needs no model, planned SmolVLM-256M and Qwen3.5-4B, and unpacked its
  engine where the loader looks. **It has not loaded a model on Windows.**

### Released

versionCode 59. `CircleAIService-3.9.0-vc59.apk`, `CircleAI-3.9.0-vc59.apk`,
`CircleAIService-Windows-3.9.0-win-x64.exe`, and `CircleAI` 3.9.0 on nuget.org
and GitHub Packages.

---

## [3.8.1] — 2026-10-06 — **3.8.0 does not restore on Android**

**Anyone referencing `CircleAI 3.8.0` from an Android project gets `NETSDK1082`.**
Use this version instead; 3.8.0 cannot be fixed in place, because a published
version is immutable.

### Fixed — ASP.NET Core code does not belong in an assembly that ships to a phone

`Hosting.Mcp` (minimal API) and `Hosting.Multiplayer` (SignalR) were folded into the
single `CircleAI` assembly in 3.8.0, which made the whole assembly require
`Microsoft.AspNetCore.App`. A `FrameworkReference` is transitive, so every Android
consumer failed to restore:

```
error NETSDK1082: There was no runtime pack for Microsoft.AspNetCore.App
available for the specified RuntimeIdentifier 'android-arm64'
```

Marking it `PrivateAssets="all"` only moved the failure later — the AOT compiler
loads every method in the assembly, and `MultiplayerHub` names
`Microsoft.AspNetCore.SignalR.Core`, which has no Android build:

```
error : AOT of image CircleAI.dll failed
  Could not load file or assembly 'Microsoft.AspNetCore.SignalR.Core'
```

Both folders now live in `src/CircleAI.Inference.Server`, the only thing that can
host them. Nothing in production referenced either — only two test files.
`CircleAI` has no ASP.NET Core dependency at all.

### Fixed — three more things the merge left behind, none visible to `dotnet test`

- **`CircleAI.Device` had no package references of its own.** It used to pick up
  `Microsoft.Extensions.Logging.Abstractions` through eight project references; after
  the merge it has one, and `CircleNeuronService` names `ILogger<>` in its own
  signatures — `CS0012`.
- **Two `AndroidAsset` paths still pointed at moved folders** —
  `espeak-ng-data.zip` (11.9 MB) and `skills.db.zip` (4.9 MB) — `XA2001`. The 3.8.0
  rewire handled `ProjectReference` and nothing else.
- **A stale `obj/Release` produced a mix of 3.7.0.0 and 3.8.0.0 assemblies** in one
  APK. A fresh timestamp is a copy, not a recompile.

### Added — `tests/CircleAI.DeviceTests`, the first suite that can see the Android heads

Every one of the other sixteen suites targets `net9.0`/`net10.0`, and a `net10.0`
project cannot reference a `net10.0-android` one. So `CircleAI.Device`,
`CircleAI.Client`, `CircleAI.Assistant.Device`, `CircleAIService` and
`CircleAI.Samples.App` were unreachable from every test in the repo — by
construction. **"5,208 tests, 0 failed" was never a statement about any of them**, and
3.8.0 shipped on the strength of it.

It is a MAUI app hosting xUnit through DeviceRunners, so the assertions need a device
or emulator. The cheap half needs neither: `dotnet build -f net10.0-android` resolves
the whole Android graph and catches `NETSDK1082`, a dangling reference or a
linker-stripped assembly in under a minute. **That belongs in the gate**, and is now
in it.

Its assertions read the shipped assembly by reflection rather than `typeof()`, so
they measure what survived trimming into the APK: all four head assemblies load, all
report one version, and `CircleAI.Core.Models.embedded_registry.json` still resolves.

### Android

`versionCode` 56 → 57 on both heads, with assemblies at `3.8.1.0`. 3.8.0's APKs were
stamped `3.8.0.0` but built from an already-corrected tree, so that number meant two
different things — the same incoherence as the 3.7.0 cut.

### Verification

16 suites, **5,208 tests, 0 failed**, plus `dotnet build -f net10.0-android`, plus
both Release APKs published and signed.

---

## [3.8.0] — 2026-10-06 — **One folder, one DLL, one package**

`nuget.org` needs one id: **CircleAI**. 3.7.0 shipped 174, because there were 174
project folders — and there were 174 project folders because that is how the code
grew, not because a class needs a folder, let alone a project, to hold its name.

### Changed — the shape, not the code

- **The 169 libraries are subfolders of `src/CircleAI`**, compiled into a single
  `CircleAI.dll` per target framework (`net9.0`, `net10.0`). **No production C# moved
  or changed for the merge**: namespaces are declared in the files, so `CircleAI.Core`
  is still `CircleAI.Core` from `Core/`. Every file moved with `git mv` — 1,427
  recorded renames — and keeps its history.
- **403 project references become 45. 175 project files in `src/` become 7.**
- A package reference to `CircleAI` replaces whichever subset of ids a consumer
  used to name. Nothing is republished under a new id, so no existing reference
  breaks — the 173 older ids simply stop moving at 3.7.0.

### Still their own project

`CircleAIService` and `CircleAI.Inference.Server` are executables that both declare
`Program` in the global namespace. `CircleAI.Maui` carries the MAUI workload and five
platform targets. `CircleAI.Device`, `CircleAI.Client` and `CircleAI.Assistant.Device`
are android-only, and `CircleAI.Core` has never compiled for android — under that
target `Activity` is ambiguous between `Android.App.Activity` and
`System.Diagnostics.Activity`.

### Fixed — what the deleted project files were carrying

- The `runtimes/**` glob with its `Link` metadata, which is what puts the native
  binaries under a *consuming* project's `bin/{tfm}/runtimes/{RID}/native/`. Without
  it every build stayed green and twelve tests died at run time with
  `DllNotFoundException: mnnbridge`.
- The import of `Inference/CircleAI.Inference.targets`, `DefaultDllImportSearchPaths`,
  and `CircleAIService`'s path to `libespeak-ng.so`.

### Changed — three P/Invokes, which is the real cost of one assembly

`DisableRuntimeMarshalling` was `CircleAI.Inference`'s alone — MNN's parameter
structs carry C++ bools the runtime marshaller will not treat as blittable — and it
now governs all 169. `GlobalMemoryStatusEx` and TurboVec's `IndexSave`/`IndexLoad`
moved to source-generated `[LibraryImport]`. They compiled perfectly and threw at the
call site, which is what that attribute always does.

One assembly also puts all of its namespaces in scope for every consumer, so five UI
test files needed a using-alias **inside** the namespace: `Home`, `Music` and `Career`
are page components *and* now namespaces, and a name from an enclosing namespace beats
an alias declared outside it.

### Changed — `AetherNetIsolationTests` keeps its guarantee, changes its measure

It walked the project graph for an `AetherNet.*` package reference; one assembly makes
that answer permanently yes, because `Aether/` and `AetherNet/` are in it. The rule was
never about assemblies — the borrow/serve code must not reach for a carrier — so it now
scans the `Mesh`, `Mesh.Hosting` and `Assistant` sources for any `AetherNet` reference.
Stricter in one way: it catches a bare `using` no project file mentions. Weaker in
another: a dependency pulled in through a helper elsewhere in the merged assembly would
not be caught. That is the honest cost of one DLL.

### Verification

**16/16 suites, 5,208 tests, 0 failed.** One `CircleAI.dll` per target, and it is the
only `CircleAI*.dll` in the output.

---

## [3.7.0] — 2026-10-06 — **The split, and a phone that decides for itself**

Circle AI becomes two APKs — a thin app and `CircleAIService`, which owns every
model — and the device stops being told what it can run and starts measuring it.
84 commits. The through-line is that a declared number can be a lie: a 22.8 GB
model claimed it needed 2.5 GB, a fallback with no fit gate believed it, and
loading it aborted the process and took a dozen system apps with it.

### Added — the two-APK split

- **Thin app + `CircleAIService`** — the service owns every model, the app owns the
  speaker and the screen, and they talk over an Android binder
  (`CircleNeuronLinkService`, `LinkVerb` row codec). The shape follows
  AetherNetService and Aether rather than inventing a third one.
- **A Windows head for the service**, so the same service exists off Android.
- **Voice end to end over the link** — the client records, the service transcribes
  and speaks, and the wake word runs a whole turn. Speaking moved to the service;
  the client kept the speaker.
- **Answers with no model loaded.** "What can you do?" is answered in **73 ms**
  with no generator constructed. `AssistantPersona` is the single owner of every
  spoken sentence.

### Added — it decides, and it says so

- **One fit rule.** `ModelFit` is the only answer to "does this model fit this
  device", and it refuses to invent an mmap discount without a *measured*
  resident figure. Budget is a share of the handset's disk, not one number for
  every phone; the form-factor ceiling is sized off the disk and leaves the phone
  10 GB.
- **The device learns from its own crashes.** A native abort during load writes a
  verdict against that model, and selection never returns it again — one strike,
  recorded, reversible only by a person. A **prediction** and a **result** no
  longer share a column.
- **It never offers what it cannot run**, and a model whose memory claim cannot be
  checked is not offered at all. An *unassessed* row is not a refusal — on a first
  launch everything is unassessed, and treating that as "cannot run" would offer
  nothing on the one run whose job is to offer everything.
- **The refusal can be argued with, out loud** — a spoken pardon, and an offer to
  clear a brain the phone cannot run. "Clear it" is deliberately not "yes".

### Fixed — the download that could not finish

A 22.8 GB fetch restarted from zero every hour for three days while a 2B answered
in its place, and nothing said a word. Five separate defects:

- **Start-up housekeeping was deleting the download it was meant to keep** — a
  `*.tmp` sweep destroyed resumable progress and kept the `.parts` marker.
- **A segmented fetch preallocates**, so a `.tmp`'s own length is never evidence of
  what has arrived. `DownloadSidecar` is now the single owner of the marker.
- **`Present` was a bool**, so a half-finished 22.8 GB download looked like nothing.
- **A segmented read that never returns** left a download nobody could rescue.
- **Android was freezing the process.** A cached process has its threads suspended,
  so the socket read never returns *and the in-process stall timer is frozen too*.
  The fetch now owns a `dataSync` foreground service. Measured: 21 346 165 150
  bytes at ~11 MB/s, SHA-256 verified, with another app in the foreground.
- **`microphone`, not `dataSync`, for the listener** — Android 14+ budgets
  `dataSync` daily, and once spent `startForeground` is refused and the service
  never starts at all.

### Added — a second backend, and images

- **llama.cpp bridge** alongside MNN, with both backends gated by what the loaded
  build can actually read, so GGUF models can be offered honestly.
- **Image generation is real** — an ONNX generator with Qwen-Image catalogued.
- **MNN prefix cache alive** after three weeks of SIGSEGV; it needed a relative
  path. Then measured, found worthless, and switched back off.
- **The GPU backend loads** after shipping unused all along — and is 22× slower
  than CPU on a Kirin 710, so it stays off by default. Engaging is not improving.

### Fixed — release engineering

- **A Release APK no longer debug-signs in silence.**
  `_CircleAIRefuseUnsignedRelease` refuses the build instead. Both heads had been
  built Release and both were wrong: one carried the platform debug certificate,
  the other had no `META-INF/MANIFEST.MF` at all, and both builds exited 0.
- **Tests that filled the disk.** `FileStream.SetLength` on NTFS physically extends
  the file, and four tests materialised the catalogue's real sizes — 22.8 GB and
  17.7 GB bundles — in parallel. `SparseStore` sets `FSCTL_SET_SPARSE` first, so a
  stand-in costs nothing. 93 tests in 43 s where three alone took 1m09s, 1m57s and
  2m25s.

### Verification

**10 043 tests, 0 failed**, across net9.0 and net10.0, 16 suites, with 0 GB of disk
delta over the whole run. Proven on hardware at `versionCode 56`: the 35B present
and refused, the 2B answering in its place, and the dead-weight offer spoken once.

---

## [3.6.0] — 2026-09-22 — **mmap un-cursed (`kvcache_mmap OFF`)**

Recorded late and deliberately brief. 3.6.0 was published to nuget.org between
2026-09-22 and 2026-09-25 for 171 package ids **without a `CHANGELOG.md` entry and
without a `v3.6.0` tag**, so there is no commit anyone can point at as its content
and no honest way to reconstruct 577 commits after the fact. Its headline was the
mmap un-curse: `kvcache_mmap OFF` ended a crash loop and let a big model run on a
small phone, with per-model mmap decided by need rather than treated as a property
of the model, and a real-RAM probe installed before the catalogue bootstrap. The
gap is left visible rather than back-filled with invention.

---

## [3.5.0] — 2026-07-18 — **The Neuron — on-device concierge, ported to all 8 languages + multilingual docs**

Adds the **Neuron**: a private, on-device second brain that decides, per turn,
whether an always-warm generalist answers or a capability-matched specialist is
hot-loaded to answer — grounded in one shared memory and persona, host-neutral,
and durable across restarts. Built on the C# reference and ported to all seven
sister languages (Python, TypeScript, Go, Kotlin, Swift, Rust, C), each adapted
to its substrate and covered by its own tests. HarmonyOS remains the single
documented gap. Also ships a multilingual README set — the Neuron explained in
17 languages, including six new African-language translations.

### Added — the Neuron (`CircleAI.Hosting`, mirrored to all 7 ports)

- **Concierge router + gate** — `INeuronRouter` / `HeuristicNeuronRouter` /
  `NeuronGate`. Per-turn keyword/length heuristics (never a model) route each
  turn to the generalist or a specialist (vision / long-context / reasoning);
  a gate can veto a specialist, and the generalist floor always answers.
- **Two-slot residency** — `ResidentSlotManager`, a RAM admission gate that
  keeps the generalist warm and hot-loads at most one specialist beside it,
  reserving RAM before loading and evicting the **specialist** first under
  memory pressure so the generalist never drops. Wired into `AIService` at the
  chat / stream / agentic call sites, gated on `AIOptions.Router` — with no
  router the path is byte-identical to before.
- **Host-neutral seam + facade** — `IChatRuntime` / `IPersistableChatRuntime`
  + `NeuronNode`, so any harness can drive the node without touching engine
  internals; `AddNeuron(...)` DI; generalist-floor KV session save/load for
  OOM/restart survival.
- **Voice** — the "Hey B" voice loop drives the Neuron (`NeuronVoice`).
- **Ported to all seven sister languages** — Python, TypeScript, Go, Kotlin,
  Swift, Rust, C. Each adapts to its substrate (rich ports mirror the two-slot
  path directly; thinner ports inject a specialist selector + factory; C ships
  a self-contained module over its callback substrate) and carries its own
  Neuron test suite.

### Added — documentation + internationalisation

- Plain-language **Neuron** section in the root README — what it is, and how a
  network of Neurons composes (clearly marked as not-yet-built vision).
- **17-language** README set under `docs/i18n/`: a new English source, the
  Neuron section added to the 10 existing translations (Arabic, German,
  Spanish, Persian, French, Japanese, Korean, Portuguese-BR, Russian, Chinese),
  and **six new African-language** READMEs — Afrikaans, Kiswahili, isiZulu,
  Sesotho, Hausa, Amharic — matching the product's own language support. A
  language bar links them all from the root README.

### Notes

- Neuron unit tests verified green per language: C# (net9 **and** net10),
  Python, Go, Rust (16/16), TypeScript (17/17), Kotlin (17/17), Swift (17/17 on
  macOS), C (full CMake library build + ctest). `AIOptions.Router` null keeps
  every existing `AIService` path byte-identical.
- The `docs/i18n` translations are AI-assisted starting points; native-speaker
  review is welcome, isiZulu especially.

## [3.4.0] — 2026-07-14 — **Cross-language test parity — 8/9 suites green + StubGuard package completions**

Brings all eight language surfaces — the C# reference plus the Go, Rust, Python,
TypeScript, Kotlin, Swift and C ports — to a verified-green unit-test state and
full public-API parity. HarmonyOS remains the single documented gap (no ArkTS
toolchain to compile-gate it). Fifteen deliberately-concise `src/CircleAI.*`
packages were completed to genuine depth (clearing the `StubGuardTests`
≥60-real-line quality gate), and every addition was mirrored across all seven
ports and re-verified.

### Added — package completions (C# reference + mirrored to all 7 ports)

- **`CircleAI.Media`** — `IMediaLibrary` / `InMemoryMediaLibrary`: `Remove`,
  `Count`, `TotalBytes`, `ByMime` (case-insensitive prefix, newest-first).
- **`CircleAI.Safety`** — `ISafetyBoard` / `InMemorySafetyBoard`:
  `IncidentCount`, `RemoveContact`, `HazardsByCategory`,
  `ContactsByRelationship`.
- **`CircleAI.Networking.Bluetooth`** — `InMemoryBluetoothTransportRegistry`:
  `AvgKbpsWrite` (previously only `AvgKbpsRead`), `Unregister`,
  `EndpointsWithService`, `ConnectedCount`.
- **`CircleAI.Networking.NearLink`** — `InMemoryNearLinkRegistry`:
  `AvgKbpsRead`, `AvgKbpsWrite`, `Unregister`, `SessionsForDevice`.
- **`CircleAI.Networking.Grpc`** — `GrpcConnectionState`, `GrpcReconnectPolicy`
  (exponential capped, overflow-safe backoff), `GrpcDeadline` — fulfilling the
  transport's documented "deadlines and reconnection" contract.
- **`CircleAI.Integration`** — six deterministic in-memory reference connectors
  (`InMemoryCalendarConnector`, `InMemoryEmailConnector`, `InMemoryNewsSource`,
  `InMemoryWeatherProvider`, `InMemoryRoutingProvider`,
  `InMemoryHomeAutomationConnector`) with reproducible weather + haversine math.
- **Vertical-domain packs** — `Accessibility`, `Agriculture`, `Beauty`,
  `Civic`, `Community`, `Creative`, `DocAnalytics`, `Faith`, `Fitness`:
  count / remove / category-filter / aggregate query methods on each in-memory
  board.
- Several ports gained modules that had never existed (Media, Safety and the
  networking transports in TypeScript/Rust/Python) — created in full, so
  parity is genuinely deeper than before.

### Fixed — cross-language determinism + port bugs surfaced by the test pass

- **C** — disabled FP contraction (`-ffp-contract=off`); a fused multiply-add
  was diverging 1 ULP from the C# reference on the belief-decay computation.
- **Python** — `SkillPackLoader` `tags:` block-sequence regex (Python `re`
  will not backtrack a greedy `\s*` the way .NET does, dropping every tag
  after the first).
- **Kotlin** — CalDAV ICS date parser was missing the required literal
  trailing `Z`, throwing on every timestamp.
- **Swift** — biosignals aggregator task-group race could drop computed stats;
  the test target had never been compiled during porting, so ~75
  `await`-inside-`XCTAssert` autoclosure errors were fixed.
- **TypeScript** — fire-and-forget event subscribers now `.catch()` async
  rejections (matching C#'s discarded-`ValueTask` semantics) instead of raising
  an `unhandledRejection`.
- **Rust** — fixture `serde(rename_all)` mismatch against the snake_case golden
  JSON; Travel nights test data.
- All ports converged on round-half-to-even for `Math.Round` byte-parity.

### Notes

- Unit-test suites verified green: C# (15 projects incl. `StubGuardTests`),
  Go, Rust (1,396), Python (2,276), TypeScript (1,413), Kotlin (1,447),
  Swift (2,140), C (130). HarmonyOS is the accepted documented gap.

## [3.3.0] — 2026-06-25 — **HER / JARVIS parity — always-on, world-aware, embodied, learns-you, reasoner**

Closes the gap between the 3.2.0 substrate ("real backends for 24 HER/Jarvis
contracts") and a companion that actually behaves like HER / JARVIS: always
listens, sees what you see, knows your day, controls your home, learns your
voice over years, and reaches you across devices. 28 deliverables across
5 phases (A=always-on, B=world-aware, C=embodied, D=learns-you, E=reasoner)
landed against existing HER/Jarvis interfaces — no new contract surfaces
introduced.

### Added — Phase A · Always-on persona

- **`CircleAI.Voice.KwsWakeWordDetector`** — low-latency ONNX keyword-spotter
  on a sliding 1 s window every 100 ms. Replaces the ASR-based
  `EnergyWakeWordDetector` for production wake-on-"Hey B". Mel-spectrogram
  feature extraction (Hamming + DFT + mel filterbank) or raw-waveform input,
  configurable threshold + cooldown.
- **`CircleAI.Maui.AlwaysOnService`** — `IHostedService` per platform:
  Android sticky `ForegroundService` with `microphone` type +
  `circleai-always-on` notification channel; iOS `AVAudioSession`
  `PlayAndRecord` with `MixWithOthers` + `AllowBluetooth` +
  interruption observer.
- **`CircleAI.Memory.Sync.CompanionConversationSyncBridge`** —
  `ConversationStateDelta` (session id, partial transcript, in-flight turn
  flag, timestamps) cross-device via the existing `SyncableEntry` pipeline.
  Move a call phone → laptop mid-stream.
- **End-to-end episodic pipeline** wired in `CompanionSession`: every
  user/assistant turn is jointly embedded via `ITextEmbedder` before
  `EpisodicMemory.RecordAsync` so `LoadRecentMemoriesAsync` can do
  embedding-based recall.

### Added — Phase B · World-aware

- **`CircleAI.Integration`** — base contracts: `ICalendarConnector`,
  `IEmailConnector`, `INewsSource`, `IWeatherProvider`, `IRoutingProvider`,
  `IHomeAutomationConnector`.
- **`CircleAI.Integration.Calendar`** — Google Calendar v3 (OAuth),
  Microsoft Graph v1.0, generic CalDAV (`REPORT` verb + ICS parser).
- **`CircleAI.Integration.Email`** — IMAP (MailKit), Gmail API v1
  (base64url), Microsoft Graph mail.
- **`CircleAI.Integration.News`** — RSS 2.0 + Atom 1.0 dual parser,
  NewsAPI / GNews, Bluesky AT-proto `searchPosts`, Mastodon public /
  hashtag timeline.
- **`CircleAI.Integration.Geo`** — Open-Meteo current + hourly with full
  WMO weather-code decoder; OSRM driving/bike/foot routing with polyline.
- **`CircleAI.Companion.ProactiveBriefingService`** — `IHostedService`
  with a configurable fire-times schedule that pulls calendar + email +
  news + weather, runs an LLM summary, and dispatches via
  `IBriefingNotifier`. Internal `TimeUntilNextFire` helper.

### Added — Phase C · Embodied

- **`CircleAI.Integration.HomeAssistant.HomeAssistantConnector`** — REST
  bridge over `/api/states` + `/api/services/{domain}/{service}` POST
  with a Long-Lived Access Token. `TurnOnAsync` / `TurnOffAsync`
  convenience surface.
- **`CircleAI.Vision.IVideoCapture` + `CircleAI.Maui.MauiCameraCapture`** —
  platform-conditional camera capture mirroring `MauiAudioCapture`:
  Android Camera2 with `ImageReader` + Y-plane extraction, iOS
  `AVCaptureSession` with `VideoDataOutput` delegate, Windows
  `MediaCapture` with `MediaFrameReader` + SoftwareBitmap → JPEG.
  `BoundedChannel`-backed `FrameQueue` for cross-thread frame hand-off.
- **`CircleAI.Vision.OnnxFaceDetector` / `OnnxFaceEmbedder` /
  `OnnxPlateRecognizer`** — YOLO-family face detection with letterbox +
  NMS, ArcFace 112×112 BGR mean-subtracted 512-D embedder (L2 normalised),
  plate-region detector. SixLabors.ImageSharp for cross-platform decode.
- **`CircleAI.Maui.HealthBoardBridge`** — `IHostedService` that polls
  Android Health Connect (ContentResolver fallback) or iOS HealthKit
  (`HKHealthStore`) and records into `IWearableBoard`.
- **`CircleAI.Maui.LocationBridge`** — Android `LocationManager`
  (GpsProvider preferred) / iOS `CLLocationManager` with
  `RequestWhenInUseAuthorization`, feeds `IChildSafetyBoard.RecordCheckIn`.

### Added — Phase D · Learns you

- **`native/mnn-bridge` 1.4.0** — adds `mnn_llm_train_lora_step` +
  `mnn_llm_save_lora` C ABI surface. Implementation is gated by
  `#ifdef MNN_BUILD_TRAIN`; when MNN is built without the training
  subsystem (the upstream binary release), both functions return the new
  `MNNBRIDGE_ERR_TRAINING_DISABLED` (-12). Bundled `libmnnbridge.dylib`
  for `osx-arm64` (built on the Mac with brew cmake + Xcode 26 / AppleClang
  17, linked against the macOS framework).
- **`CircleAI.Inference.LoRAAdapterManager.TrainStep / SaveAdapter`** —
  managed P/Invoke for the new native surface. `NotSupportedException`
  with the explicit "rebuild MNN with `-DMNN_BUILD_TRAIN=ON`" guidance
  when -12 returns.
- **`CircleAI.Inference.FeedbackTrainingQueue`** — line-delimited JSON
  file-backed queue (`TrainingSample` records) with atomic drain.
- **`CircleAI.Inference.NightlyAdapterTrainer`** — `IHostedService`
  with `NightlyAdapterTrainerOptions` (`MinBatchSize`,
  `MaxSamplesPerRun`, `LearningRate`, `LoRARank`, `AdapterPath`,
  `Interval`, `ShouldFireNow`, `Tokenizer`). Drains the queue, runs
  `TrainStep` per sample, atomically `SaveAdapter` + `Apply`. Char-level
  fallback tokenizer. Re-queues on training-disabled.
- **`CircleAI.Memory.Sync.LoraAdapterSyncBridge`** — base64-encoded
  adapter bytes propagate across devices as `LoraAdapterSnapshot`
  syncable entries.

### Added — Phase E · Reasoner

- **`CircleAI.Companion.ReasoningLoopInnerMonologue`** — real o1 /
  DeepSeek-R1 style inner monologue using
  `IChatGenerator.StreamFragmentsAsync` with `IncludeReasoning = true`.
  Captures `Reasoning`-kind fragments as the thought; `Content`
  fragments form the visible answer. Replaces `TemplateInnerMonologue`.
- **`CircleAI.Companion.SqliteKnowledgeGraph` +
  `LlmKnowledgeGraphExtractor`** — `kg_nodes` + `kg_triples` SQLite
  triple store with indexes; LLM-driven entity / relation extractor with
  JSON-strict prompt + defensive bracket-finding parser. Replaces
  `AdjacencyPersonalKnowledgeGraph`.
- **`CircleAI.Companion.SqliteHippoRagStore`** — real
  Personalised PageRank walk over the personal KG (damping 0.85, 32
  iterations) seeded from query terms. Multi-hop recall returns top-K
  nodes as `MemoryHit` with PR mass as score.
- **`CircleAI.Companion.BayesianWorldModel`** — online-learning Naive
  Bayes classifier over (observations → outcome) pairs with Laplace
  smoothing. Softmax-normalised posteriors. Replaces
  `FrequencyWorldModel`.
- **`CircleAI.Companion.SequencePredictiveEngine`** — variable-order
  (default 3-gram) Markov chain over the user's event timeline with
  back-off weighting and per-event inter-arrival forecasting. Replaces
  the slot-of-week `HistogramPredictiveEngine`.
- **`CircleAI.Voice.OnnxSpeakerIdentity` +
  `CircleAI.Companion.OnnxSpeakerIdentityAdapter`** — ECAPA-TDNN-style
  speaker embedder (log-mel or raw waveform input) with JSON
  enrollment store, running-mean centroid update, cosine-similarity
  match. Replaces the MFCC `EnergyBandVoiceIdentity`.
- **`CircleAI.Voice.OnnxSpeechEmotionDetector` +
  `CircleAI.Companion.OnnxSpeechEmotionSensor`** — wav2vec2-style speech
  emotion ONNX with Russell-circumplex arousal / valence mapping per
  label. Plugs into `IEmotionSensor` via a base64-audio key in the
  fused-signal JSON.
- **`CircleAI.SelfBench`** — new project: `BenchTask` / `BenchResult` /
  `BenchSummary` records, `BuiltInScorers` (exact / substring / regex /
  numeric-tolerance), `BenchRunner`, `AbBenchRunner` with
  `RegressionGateConfig` (mean-score threshold, p95 latency cap,
  critical-task regression cap), `BenchSuiteRegistry` with a built-in
  10-task default suite (math, factual, format, refusal, reasoning).
- **`CircleAI.Companion.SelfBenchSelfImprovementLoop`** — implements
  `ISelfImprovementLoop` by orchestrating SelfBench: baseline vs
  candidate `IAIService`, regression-gated promotion.

### Changed

- Version-aligned every 3.x runtime package from 3.2.0 → 3.3.0 (49
  packages), seven new packages join the runtime tier at 3.3.0
  (`CircleAI.Integration`, `…Calendar`, `…Email`, `…News`, `…Geo`,
  `…HomeAssistant`, `CircleAI.SelfBench`). Touched 1.x packages bumped
  one minor: `CircleAI.Companion` 1.2.0 → 1.3.0,
  `CircleAI.Voice` 1.2.0 → 1.3.0, `CircleAI.Memory` 1.3.0 → 1.4.0.
- `native/mnn-bridge/CMakeLists.txt` — macOS framework search path
  (`-F${MNN_FRAMEWORK_PARENT}`) so `<MNN/...>` includes inside
  MNN.framework headers resolve via the framework name; needed because
  `MNN/expr/Expr.hpp` is referenced from MNN's own `llm/llm.hpp` and
  the bundle's Headers directory has no `MNN/` subfolder.

### Fixed

- `CircleAI.Voice.KwsWakeWordDetector` — `ReadOnlyMemory<byte>.AsSpan(...)`
  doesn't exist; replaced with `.Span.Slice(...)`.
- `CircleAI.Inference.csproj` — added
  `Microsoft.Extensions.Hosting.Abstractions` +
  `Microsoft.Extensions.Logging.Abstractions` (required by
  `NightlyAdapterTrainer : IHostedService`).
- `CircleAI.Maui.MauiCameraCapture` — `Android.Media.ImageFormatType`
  doesn't exist; corrected to `Android.Graphics.ImageFormatType`.

### Build verification

- `CircleAI.Companion` (net9.0) — green; transitively builds
  `Core / Memory / Embeddings / Integration / Domain / Identity /
  Sync / Languages / Voice / Tools / Hosting / Networking / Inference /
  SelfBench`.
- All five `CircleAI.Maui` TFMs — `net9.0`, `net10.0`,
  `net10.0-android`, `net10.0-ios`, `net10.0-maccatalyst`,
  `net10.0-windows10.0.19041.0` — green.
- `CircleAI.Integration.{Calendar,Email,News,Geo,HomeAssistant}` + 
  `CircleAI.Vision` — green.
- Native `libmnnbridge.dylib` (osx-arm64) — built on Mac
  (Xcode 26 / AppleClang 17), linked against MNN.framework, copied
  into `src/CircleAI.Inference/runtimes/osx-arm64/native/` alongside
  the staged `libMNN.dylib` (15.7 MB).

## [3.2.0] — 2026-06-22 — **HER / Jarvis lift — companion substrate**

Seven new packages port working backends from CircleUp + Concierge into
the CircleAI substrate so any consumer can light up a HER- / Jarvis-class
companion experience without re-deriving the protocol scaffolding. Every
new package ships contracts + null + real backends + a fail-soft DI path.

### Added

- **`CircleAI.Companion.Proactive`** — generic proactive scheduler lifted
  from CircleUp's workflow engine (vault coupling stripped). 5-field cron
  expression parser, per-(context, id) last-run tracking,
  `IProactiveTaskSource` / `IProactiveTaskRunner` /
  `IProactiveScheduler` abstractions, in-memory + delegate impls, plus
  an `IHostedService` that ticks every minute and refreshes every five.
- **`CircleAI.Hosting.CloudFallback`** — multi-provider chat fallback
  (lift of Concierge's working OpenAI / Anthropic / Gemini runtimes).
  SSE streaming, fail-soft "not configured" sentinel frame, and a
  composite `CloudFallbackChain` that walks providers in order, skipping
  the unconfigured ones and falling through on mid-stream failure.
- **`CircleAI.Speech.Cloud`** — cloud voice loop. OpenAI Whisper
  recognizer (PCM-16 mono wrapped in a WAV envelope so Whisper accepts
  it), OpenAI TTS synthesizer with `response_format=pcm` honouring the
  `SynthesisResult.AudioPcm16Mono` contract, plus a generic regex
  `KeywordVoiceIntentRouter` lifted from CircleUp (vault-specific
  intents stripped, host-supplied intent list).
- **`CircleAI.Vision.Cloud`** — cloud image generation. New
  `IImageGenerator` contract (CircleAI.Vision is detection-only). DALL-E
  + Stability AI implementations lifted from Concierge, plus an
  `ImageGeneratorFallbackChain`.
- **`CircleAI.Plugins`** — plugin host + marketplace + lifecycle, lifted
  from CircleUp. Per-plugin collectible `AssemblyLoadContext`, JSON
  registry with declarative `workspace.read` / `workspace.write` /
  `events.subscribe` permissions, marketplace catalog, hot-reload via
  `ReloadAsync`. CircleUp's vault-specific event bus generalised to a
  string-keyed `IPluginEvents`.
- **`CircleAI.Hosting.Mcp`** — MCP (Model Context Protocol) JSON-RPC 2.0
  endpoint lifted from CircleUp's `MapMcpApi`. Vault tool surface
  generalised: hosts register `IMcpTool` + `IMcpResourceProvider` via
  DI, the substrate handles `initialize` / `tools/list` / `tools/call` /
  `resources/list` / `resources/read`. Single + batch requests; pure-DI
  `DispatchAsync` entry point makes it testable without ASP.NET Core.
- **`CircleAI.Hosting.Multiplayer`** — SignalR collaboration hub lifted
  from CircleUp's `CollabHub`. "Note" generalised to "document";
  `IOwnerProvider` replaced with `IMultiplayerPeerIdentity`. Per-doc
  rooms with last-writer-wins on the body, live cursor positions, and
  presence. Covers the 95 % case without a CRDT port.

### Changed

- Version-aligned every 3.x package from 3.1.0 → 3.2.0 (50 packages).
- Fixed a latent DI bug in
  `CircleAI.Hosting.CloudFallback.ServiceCollectionExtensions`: the
  options factory was being registered as `Func<IServiceProvider, T>`
  instead of `T`, so `Add*ChatGenerator` calls would have failed at
  resolution time. Unwrapped via `sp => optionsFactory(sp)` for OpenAI,
  Anthropic, Gemini; same pattern applied to `Speech.Cloud` and
  `Vision.Cloud`.

### Tests

- `Circle32ProactiveTests` — 20 tests covering cron parsing,
  refresh / tick / event / RunById paths, multi-tenant context separation.
- `Circle32CloudFallbackTests` — 11 tests covering each provider's
  metadata + fail-soft no-key behaviour + chain skipping / sentinel
  detection / order preservation.
- `Circle32SpeechCloudTests` — 14 tests covering Whisper + TTS
  fail-soft, PCM defaults, regex intent matching, capture extraction,
  trim + implicit-group filtering.
- `Circle32VisionCloudTests` — 13 tests covering each generator's
  metadata + fail-soft + null + fallback chain configuration paths.
- `Circle32PluginsTests` — 18 tests covering events pub/sub + dispose,
  registry round-trip + persistence + permission grant/revoke + uninstall,
  marketplace parsing, permissioned context gating, loader empty-folder
  safety.
- `Circle32McpTests` — 15 tests covering initialize, notifications,
  tools/list, tools/call (success + tool-level error + unknown +
  missing-name), resources/list + read (success + unknown scheme +
  missing uri + not-found), unknown method, malformed request.
- `Circle32MultiplayerTests` — 9 tests covering guest identity defaults
  + colour stability + uniqueness + default value, static rev/peers
  helpers.

All 100 new tests pass on both `net9.0` and `net10.0`.

## [3.1.0] — 2026-06-18 — **Video pillar foundation**

Adds a new contract surface — `CircleAI.Video` — for short-form
text-to-video generation, plus the device-fit gates that let the
BestFit selector surface video-capable models *only* on devices that
can actually run them.

The driving use case is **txtMe Video Mail**: sender video-calls, no
answer, types a text message; the recipient's on-device B! (where
capable) renders the message as a short styled video — public-domain
or original-character voice — and plays it back. On phones that can't
honour the GPU budget, the toggle is hidden entirely; on phones with
a desktop peer reachable over AetherNet, the work is offloaded via
the RT-12 v2 cross-tier path that shipped in 2.7.0.

### Added

- New package **`CircleAI.Video`** (contracts only). Three interfaces:
  - `IVideoGenerator` — text + optional style + optional reference
    frame + optional audio track → short video (`mp4`).
  - `IStyleScript` — rewrite a user message in a chosen style's voice
    using the existing `IChatGenerator`. No new model needed for this
    leg — pure system-prompt work.
  - `IStyleReference` — registry of registered styles (public-domain
    illustrations, original-character renders, genre presets). Drives
    the host's style-picker UI and the generator's grounding lookup.
- Primitives — `StyleId`, `VideoResolution` (P480 / P720 / P1080),
  `StyleReferenceFrame`, `StyleAttribution`, `StyleReference`,
  `AudioTrack`, `VideoGenerationRequest` / `VideoGenerationResult`,
  `StyleScriptRequest` / `StyleScriptResult`.
- Null implementations — `NullVideoGenerator`, `NullStyleScript`,
  `InMemoryStyleReference`. The InMemoryStyleReference is genuinely
  production-suitable; the other two fail closed (empty result,
  pass-through text).
- **`ChatCapability.Video`** flag in `CircleAI.Inference`. Consumers
  declare `RequiredCapabilities |= ChatCapability.Video` and the
  selector finds an entry that satisfies it AND fits the device.
- **`ModelEntry.MinVramGb`** (nullable `double`) in
  `CircleAI.Core.ModelRegistryService`. Video models declare it;
  text-only models leave it null. Selector filters out entries the
  device can't satisfy.
- **`DeviceProbe.VramGb`** (nullable `double`) in `CircleAI.Core`.
  Populated by platform adapters (Metal device query on Apple, NVML
  on CUDA, Vulkan memory props on AMD/Intel, ActivityManager-derived
  on Android). The `Snapshot()` factory grew a new optional
  `vramGbOverride` parameter so wiring a host probe is one line.

### Real backends — shipping in 3.1.x

- **CogVideoX-2B** (THUDM / Zhipu AI) — 2B params, 6-second clips at
  720×480, INT8/FP8 quantisable, lives on ModelScope. Apache-2.0
  compatible. Same Chinese-sovereign family as Qwen/MNN. ONNX → MNN
  conversion is the inflight work.
- **LTX-Video distilled-2B** (Lightricks) — runner-up; faster than
  CogVideoX on the same hardware. Image-to-video mode built-in.

### Why the gate matters

CogVideoX-2B needs ~6 GB VRAM quantised. A phone has 2–8 GB *system*
RAM total. The MinVramGb gate is what makes the difference between
"feature is hidden on this device" and "feature crashes on first
tap." It's the same pattern as `MinRamGb` did for the text models —
just on a different memory axis.

### Versions

All 43 packages bumped to **3.1.0** (the 42 from the 3.0.1 line plus
the new `CircleAI.Video`).

### Tests

13 new contract-surface tests in
`tests/CircleAI.Tests/Circle31ContractTests.cs` covering the three
null implementations, the in-memory style catalogue, the new
capability flag, and the new MinVramGb / VramGb fields on
ModelEntry and DeviceProbe.

---

## [2.0.3] — 2026-06-17

Managed-only point release: tool-catalog contract skeleton (composio
pattern-port, MIT). Lets downstream consumers (circle-concierge,
Observer's IObserverTool wiring) start building `IToolProvider`
implementations against a stable contract while 2.5.0 brings the full
catalog (semantic search + bundled SaaS integrations + optional
Composio adapter).

### Added

- **`CircleAI.Hosting.Tools` namespace.** Contracts + default in-memory
  implementation, fresh Apache 2.0 code (composio architecture is the
  reference; we don't vendor their SDK).
  - `ToolDescriptor` record — Name / Description / Provider / JsonSchema /
    AuthScheme / Tags / Examples.
  - `ToolExecutionResult` record — Success / Result / Error / DurationMs.
  - `IToolCatalog` — Upsert / Get / List / Search / ListByProvider.
  - `IToolProvider` — DiscoverAsync + IsAvailableAsync (vendor / MCP /
    AetherNet / optional Composio adapter).
  - `IToolExecutor` — schema-validated dispatch surface.
  - `InMemoryToolCatalog` — keyword-substring search with
    name-weighted scoring; thread-safe via `ConcurrentDictionary`.
  - `ToolCatalogExtensions.ImportFromAsync` — drain any provider's
    discovery into a catalog (call once at startup).

Semantic search and the bundled clean-room SaaS integrations (Gmail,
Slack, GitHub, Drive, Discord) land with 2.5.0; the optional
`CircleAI.Tools.Composio` adapter ships as a separate companion
package.

### Versions

All 8 packages bumped uniformly to **2.0.3**.

### Tests

7 new (Upsert / Remove / List sort / ListByProvider / Search ranking /
Search topK / ImportFromAsync).

---

## [2.0.2] — 2026-06-17

Managed-only point release: skill-pack auto-import on host start.

### Added

- **`SkillPackSource`** — declarative source record (Name / RepoUrl /
  GitRef / License / SkillSubdir / EstimatedSkillCount /
  IsDefaultEnabled / DefaultTags).
- **`KnownSkillPacks`** — default catalogue of 8 packs:
  - `bhengubv/awesome-agent-skills` (1000+, Apache 2.0)
  - `mukul975/Anthropic-Cybersecurity-Skills` (754, Apache 2.0 — MITRE / NIST / ATLAS / D3FEND / AI RMF)
  - `mukul975/Privacy-Data-Protection-Skills` (282, Apache 2.0 — GDPR / CCPA / EU AI Act / HIPAA / LGPD / PIPL / DPDP)
  - `bhengubv/Claude-BugHunter` (51, Apache 2.0)
  - `bhengubv/last30days-skill` (1, MIT)
  - `bhengubv/eduba-brand` (1, pattern-port — Eduba brand voice + tokens)
  - `bhengubv/career-ops` (14, MIT — default-disabled, awaits 2.0.3 format adapter)
  - `bhengubv/build-your-own-x` (educational corpus — default-disabled, awaits synthesiser)
- **`IPackDownloader`** + `HttpPackDownloader` — GitHub-tarball fetcher
  using `System.Formats.Tar`. Caches under
  `%LOCALAPPDATA%/CircleAI/skill-packs/` with a configurable TTL
  (default 7 days). Tests substitute `FakePackDownloader`.
- **`SkillPackSourcesOptions`** + **`SkillPackAutoImporter`** —
  `ImportEnabledAsync(onError, ct)` walks every default-enabled or
  explicitly-enabled pack, calls `SkillPackLoader.ImportAsync`, returns
  one `SkillPackManifest` per successfully-imported pack. Per-pack
  failure surfaces through `onError`; the rest still import.

### Compatibility

Non-breaking. The auto-importer is opt-in — existing 2.0.1 callers that
don't construct a `SkillPackAutoImporter` see no behaviour change.

### Versions

All 8 packages bumped uniformly to **2.0.2**.

### Tests

5 new tests (12 total in the SkillPack* suite). Full suite stays green
on net9.0 + net10.0.

---

## [2.0.1] — 2026-06-17

Managed-only point release covering the three 2.0.x follow-up items
from the runtime-2.0 roadmap, plus the macOS native dylibs for RT-09b.

### Added

- **(2.0.1) Skill pack harness.** `CircleAI.Skills` gains
  `SkillPackLoader` — Claude Code-format `SKILL.md` parser + importer
  over the existing `ISkillStore`. Compatible with
  `bhengubv/Claude-BugHunter` (51 hunting skills) and
  `bhengubv/awesome-agent-skills` (1000+ community skills). Walks a
  pack directory recursively, parses YAML frontmatter + markdown body,
  stamps a `pack:<name>` tag, returns a `SkillPackManifest`.

- **(2.0.2) Generative UI plug point.** `CircleAI.Hosting.GenerativeUI`
  exposes `IGenerativeUIRenderer` + a strict catalog-validated
  `JsonRenderParser`. Pattern adopted from `bhengubv/json-render`: the
  LLM emits a JSON tree, the parser validates against a `UiCatalog`
  (card / list / button / textBlock / image by default), the host
  renders into native UI (MAUI controls, HTML, terminal, etc.).
  Includes a `DescribeCatalogForPrompt` helper that produces the
  system-prompt constraints.

- **(2.0.3 / RT-12 v1) Mesh capability discovery.**
  `CircleAI.AetherNet` gains `MeshCapabilityAdvertisement` +
  `IMeshCapabilityRegistry` + `InMemoryMeshCapabilityRegistry`. Peers
  publish what they have loaded ("Qwen3-1.7B with 2048 free KV tokens
  on a Phone tier"); the registry queries by model + min-free-KV +
  staleness. v1 is contracts + in-memory; the AetherNet transport
  binding lands with RT-12 v2 actual offload in 2.7.0.

- **(RT-09b cross-build progress)** `turbovecbridge` Rust cdylib now
  ships for `osx-arm64` + `osx-x64` in addition to `win-x64` (3 of 8
  RIDs). Linux + Android + iOS queued for the next build-server pass.

### Changed

- All 8 packages bumped uniformly to **2.0.1**: Core, Inference,
  Hosting, Hosting.InferenceBridge, Inference.Server, Embeddings.Local,
  Skills, AetherNet.

### Tests

23 new tests (7 SkillPackLoader + 8 JsonRenderParser + 8
MeshCapabilityRegistry). Full suite stays green on net9.0 + net10.0.

---

## [3.0.1] — 2026-06-17 — **Naming + metadata cleanup**

### Renamed

- **`CircleAI.MediaServer` → `CircleAI.MediaHub`** (Plex + beatsync media-server contracts).
- **`CircleAI.Guardrails` → `CircleAI.ContentPolicy`** (Sponsio refusal/audit/injection contracts).

Both old names existed only as a workaround for collisions with the v1.2.0 personal-safety / content-production domain packs (`CircleAI.Safety`, `CircleAI.Media`). `CircleAI.MediaServer 3.0.0` and `CircleAI.Guardrails 3.0.0` are on nuget.org and stay there (the API key scope is push-only — no unlist), but nothing newer ships under those IDs. New consumers: `dotnet add package CircleAI.MediaHub`, `dotnet add package CircleAI.ContentPolicy`.

### Fixed

- Description-prefix drift across all 42 csprojs — every `(2.X.0)` historical prefix tag in the `<Description>` field normalized to `(3.0.1)`.

### Versions

All 42 packages bumped to **3.0.1**.

---

## [3.0.0] — 2026-06-17 — **The contingency runtime**

**The strategic 3.0.0 release.** Five new packages close the loop on
the "if Claude Code / Codex / Cursor get banned, CircleAI is what we
have left" doctrine. The cornerstone is **`CircleAI.DevTools`** — the
contract surface a Geek-Network IDE or agent shell binds to.

### Breaking

None. 3.0.0 is purely additive over 2.9.0; all 2.x packages are bumped
to 3.0.0 alongside the new ones. SemVer major bump signals the
strategic-doctrine shift from "mobile runtime" to "complete sovereign
AI stack". Consumers can upgrade 2.9.0 → 3.0.0 with no code changes.

### Added

- New package **`CircleAI.Research`** (the_well + UnifiedFieldTheory + arxiv):
  `IResearchCorpus`, `IPaperRetrieval`, `ICitationGraph`.
- New package **`CircleAI.Games`** (flame + Doom.Mobile):
  `IGameLoop`, `IInputMap`, `ISceneGraph`.
- New package **`CircleAI.AutonomousBiz`** (show-me-the-money pattern):
  `ITreasury`, `IRevenueLoop`, `IDecisionLog`.
- New package **`CircleAI.CodeUnderstanding`** (Understand-Anything pattern):
  `ICodeIndexer`, `ICodeSearch`, `ISymbolGraph`.
- New package **`CircleAI.DevTools`** — **the cornerstone**:
  `ICodeEditor`, `IInlineSuggester`, `IAgentShell`, `IPatchPlanner`, `IRefactorTool`.

### Versions

All 41 packages bumped to **3.0.0**.

### Tests

14 new contract tests. **174 total contract-surface tests across the 2.x → 3.0 line.**

### Doctrine

CircleAI is now a complete sovereign AI runtime: inference, hosting,
networking, vision, speech, on-device specialists, full server-farm
operational tooling, banking, markets, pipelines, workflows, CRM,
build farm, micro-agents, scientific research, autonomous business,
code understanding, and the IDE / agent-shell contract surface itself.

If the West pulls Claude Code, Codex, Cursor — the Geek Network can
ship its own replacement on top of CircleAI 3.0.0 without re-architecting
anything. **Nothing was left on the table.**

---

## [2.9.0] — 2026-06-17

**"DevOps + build-farm — the final 2.x release"**. Eight new packages
close out the 2.x line: build farm, dep-bot, doc analytics, snapshot
testing, distribution, media server, Windows automation, micro-agents.

CircleAI 2.x is now feature-complete as a contingency runtime — if
Western dev tools (Claude Code, Codex, Cursor) get banned, CircleAI
covers the surface from inference through devops, banking, markets,
workflows, and CRM. Real backends will land in the 2.x.1 dot-releases.

### Added

- New package **`CircleAI.BuildFarm`** (OSX-KVM + macos): `IBuildAgentPool`, `IBuildJobRunner`, `IBuildArtifactStore`.
- New package **`CircleAI.DepBot`** (renovate): `IDependencyAnalyzer`, `IDependencyUpdater`.
- New package **`CircleAI.DocAnalytics`** (papermark): `IDocumentTracker`, `IDocumentInsights`.
- New package **`CircleAI.Testing`** (Verify): `ISnapshotComparer`, `IGoldenStore`.
- New package **`CircleAI.Distribution`** (FileSync over AetherNet): `IFileSync`, `IPeerAdvertiser`.
- New package **`CircleAI.MediaServer`** (pms-docker-plex + beatsync): `IMediaLibrary`, `ISyncedPlayback`. Named with "Server" suffix to avoid collision with the v1.2.0 `CircleAI.Media` content-production domain pack.
- New package **`CircleAI.WindowsAutomation`** (mcp-windows-automation): `IUiAutomationDriver`.
- New package **`CircleAI.MicroAgents`** (picoclaw + hermes-desktop-os1): `IMicroAgent`, `IMicroAgentHost`.

### Versions

All 36 packages bumped to **2.9.0**.

### Tests

14 new contract tests (160 total contract-surface tests across the 2.x line).

### 2.x line wrap-up

Across 2.0 → 2.9 we shipped **36 packages** covering: inference,
hosting, networking, skills, vision, speech, domain specialists, tools
catalog, inputs, spatial, observer, guardrails, model-alignment, server
farm, observability, k8s operator, spec-driven dev, banking, markets,
pipelines, workflows, visualization, collaboration, CRM, build farm,
dep-bot, doc analytics, snapshot testing, distribution, media server,
Windows automation, and micro-agents. Nothing was left on the table.

Real backends (`*.csproj` description fields point at 2.x.1) land
opportunistically; the contract surface is stable and downstream
consumers can compile against it today.

---

## [2.8.0] — 2026-06-17

**"Server domain packs"**. Seven new packages — banking, markets,
pipelines, workflows, visualization, collaboration, CRM. Lets a host
build an AI that operates inside its line-of-business stack.

### Added

- New package **`CircleAI.Banking`** (OBP-API + fineract + hyperswitch):
  `IAccountReader`, `ILedgerWriter`, `IPaymentProcessor`.
- New package **`CircleAI.Markets`** (OpenBB + StockSharp):
  `IMarketDataFeed`, `IInstrumentCatalog`, `IOrderRouter`.
- New package **`CircleAI.Pipelines`** (etl + airbyte + mysql-mcp + postgres-mcp):
  `IPipelineSource`, `IPipelineSink`, `IPipelineExecutor`, `IDatabaseQueryTool`.
- New package **`CircleAI.Workflows`** (restate + automatisch + paca):
  `IWorkflowDefinitionStore`, `IWorkflowRunner`, `IWorkflowState`.
- New package **`CircleAI.Visualization`** (superset + scalar + webstudio):
  `IDashboardDefinitionStore`, `IApiDocBuilder`, `ISiteBuilder`.
- New package **`CircleAI.Collaboration`** (mattermost pattern-port):
  `IChannelStore`, `IMessageStore`, `IPresence`.
- New package **`CircleAI.CRM`** (twenty pattern-port):
  `IContactStore`, `IDealPipeline`, `IActivityLog`.

### Versions

All 28 packages bumped to **2.8.0**.

### Tests

14 new contract tests.

---

## [2.7.0] — 2026-06-17

**"Server-farm tier"**. Four new packages bring the runtime to the
"CTO/CIO can deploy this in our datacenter" doctrine — multi-tenant
routing, gRPC + batch + sharding contracts, OTel observability,
k8s operator (kagent), and spec-driven scaffolding.

### Added

- New package **`CircleAI.Inference.Server.Enterprise`**:
  - `ITenantRouter` (per-tenant quotas + node choice)
  - `IBatchScheduler` (coalesce small requests)
  - `IModelShardPlanner` (very-large-model sharding)
  - `ICrossTierOffload` (RT-12 v2 — phone borrows server brain)
  - `ServerTier` enum (SingleNode / Server / ServerFarm)
- New package **`CircleAI.Observability`**:
  - `IMetricSink` (OTel + Prometheus)
  - `ITraceSink` (OTel spans)
  - `IDashboardPublisher` (Grafana + claude-team-dashboard)
- New package **`CircleAI.Operator`** (kagent pattern):
  - `IModelOperator` (reconcile CRDs)
  - `IDeploymentObserver` (lifecycle events)
- New package **`CircleAI.SDD`** (spec-kit pattern-port):
  - `ISpecificationStore`
  - `ISpecificationValidator`
  - `ISpecToScaffold` (codegen)

### Versions

All 21 packages bumped to **2.7.0**.

### Tests

12 new contract tests.

---

## [2.6.0] — 2026-06-17

**"Observer + Guardrails + ModelAlignment"**. Three new packages.

**Observer** is a pattern-port of `bhengubv/Observer` (AGPL upstream
→ rewritten fresh under Apache 2.0 per the
`feedback_no_license_means_pattern_port.md` rule). On-device
perceive-reason-act loop with pluggable sensors and a tool registry.

**Guardrails** is a Sponsio-pattern-adoption — separate from the
existing personal-safety domain pack `CircleAI.Safety`. Naming chosen
to avoid collision with the v1.2.0 `CircleAI.Safety` domain package.

**ModelAlignment** is an OBLITERATUS pattern-port: targeted
abliteration toolkit + audit-publish-gate so abliterated weights
cannot be accidentally shipped upstream.

### Added

- New package **`CircleAI.Observer`** (Apache 2.0 fresh write):
  - `ISensor` (camera / mic / GPS / phone-state)
  - `IObservationToolbox` (in-memory default ships)
  - `IObservationLoop` (perceive → reason → act tick)
- New package **`CircleAI.Guardrails`** (Sponsio pattern-adoption):
  - `IContentFilter` + `IRefusalPolicy` + `IPromptInjectionDetector`
  - `ISafetyAuditLog`
  - All Null impls fail-closed.
- New package **`CircleAI.ModelAlignment`** (OBLITERATUS pattern-port):
  - `IAlignmentToolkit` (apply / revert / list)
  - `IAlignmentAuditor` (asserts ok-to-publish)

### Versions

All 17 packages bumped to **2.6.0**: Core / Inference / Hosting /
Hosting.InferenceBridge / Inference.Server / Embeddings.Local /
Skills / AetherNet / Vision / Speech / Domain / Tools.Catalog /
Inputs / Spatial / **Observer (new)** / **Guardrails (new)** /
**ModelAlignment (new)**.

### Tests

10 new contract tests.

---

## [2.5.0] — 2026-06-17

**"Tools.Catalog full + Inputs + Spatial"**. Three new packages.
Tools.Catalog adds the missing "+1000 tools" surface around the
lightweight `IToolCatalog` shipped in 2.0.3 — provider directory,
credential store, OAuth2 flow driver, quota guard, namespace store.
Inputs covers URL / HTTPS / video / MCP-side scrape / terminal-cast.
Spatial covers map tiles / radar / sky / 3D-scenes.

### Added

- New package **`CircleAI.Tools.Catalog`** (composio pattern-port):
  - `IProviderCatalog` (list / get / semantic search)
  - `ICredentialStore`
  - `IOAuth2FlowDriver`
  - `IQuotaGuard`
  - `IToolNamespaceStore`
- New package **`CircleAI.Inputs`**:
  - `IWebScraper` (ConvertX pattern)
  - `IStealthHttpClient` (Scrapling pattern)
  - `IVideoIngest` (openvid)
  - `IMcpWebScrape`
  - `ITerminalCast` (ASCILINE pattern)
- New package **`CircleAI.Spatial`**:
  - `IGeoTileSource` (deck.gl + cesium)
  - `IRadarReadout` (RADAR)
  - `ISkyTracker` (skylight)
  - `I3DSceneRenderer` (flame + anime)

### Versions

All 14 packages bumped to **2.5.0**: Core / Inference / Hosting /
Hosting.InferenceBridge / Inference.Server / Embeddings.Local /
Skills / AetherNet / Vision / Speech / Domain / **Tools.Catalog (new)** /
**Inputs (new)** / **Spatial (new)**.

### Tests

12 new contract tests.

---

## [2.4.0] — 2026-06-17

**"Domain specialists — contract surface"**. New `CircleAI.Domain` pack
covering 9 specialist plug points: Food (EPICure), Finance (quant-mind),
FinancialAgent (dexter), Presentations (presenton), JobSearch
(career-ops → TheJobCenter), Memory.MemPalace, Memory.HippoRAG (NeurIPS
'24 / ICML '25), Swarm (MiroFish over AetherNet), Identity.LoRA (RT-10).
Null implementations ship out of the box. Real backends land in 2.4.1.

### Added

- New package **`CircleAI.Domain`**:
  - Food — `IFoodEmbeddings` (EPICure)
  - Finance — `IFinanceRetrieval` (quant-mind), `IFinancialAgent` (dexter)
  - Presentations — `IPresentationGenerator` (presenton)
  - Job search — `IJobSearchPipeline` (career-ops; powers TheJobCenter)
  - Memory — `IMemPalaceStore`, `IHippoRagStore`
  - Swarm — `ISwarmCoordinator` (MiroFish over AetherNet)
  - Identity — `IPersonalLoRA` (RT-10, conditional)
  - Null implementations for all 9; fail-safe defaults.

### Versions

All 11 packages bumped to **2.4.0**: Core / Inference / Hosting /
Hosting.InferenceBridge / Inference.Server / Embeddings.Local /
Skills / AetherNet / Vision / Speech / **Domain (new)**.

### Tests

9 new contract tests.

---

## [2.3.0] — 2026-06-17

**"Speech + OCR pack — contract surface"**. New `CircleAI.Speech`
package: `ISpeechRecognizer` (ASR) + `ISpeechSynthesizer` (TTS) +
`IWakeWordDetector` (KWS for "Hey B") + `IOpticalCharacterRecognizer`
(OCR). Null implementations ship out of the box. Real backends —
FunASR + yapsnap + ChatTTS + Hey-Snips-pattern KWS + PaddleOCR — land
in **2.3.1**.

### Added

- New package **`CircleAI.Speech`**:
  - Primitives — `TranscribedSegment`, `TranscriptionResult`,
    `SynthesisResult`, `OcrResult`, `OcrTextBlock`, `WakeWordEvent`.
  - Contracts — `ISpeechRecognizer`, `ISpeechSynthesizer`,
    `IWakeWordDetector`, `IOpticalCharacterRecognizer`.
  - Null implementations — fail-closed defaults; recogniser returns
    empty text, synthesiser returns zero-length buffer, OCR returns
    empty blocks, wake detector subscribes successfully but never
    fires.

### Versions

All 10 packages bumped to **2.3.0**: Core / Inference / Hosting /
Hosting.InferenceBridge / Inference.Server / Embeddings.Local /
Skills / AetherNet / Vision / **Speech (new)**.

### Tests

6 new contract tests.

---

## [2.2.0] — 2026-06-17

**"Vision pack — contract surface"**. New `CircleAI.Vision` package
ships every IFace* / IDocumentVerifier / IPlateRecognizer /
IBluetoothAnomalyDetector interface plus fail-closed Null
implementations. Real backends — compv (CV foundation), facex, the
FaceLivenessDetection-SDK, KYC-Documents-Verif-SDK, ultimateALPR-SDK,
Bluehound — land in **2.2.1** when the C++ SDKs are vendored under
`native/<sdk>/`. Lets the integrators (PhonePin biometric auth, Sdpkt
wallet KYC, TagMe / Panik vehicle features, AetherNet adversary
detection) build against the surface today.

### Added

- **New package: `CircleAI.Vision`**.
  - Primitives — `BoundingBox`, `LandmarkPoint`, `DetectedFace`,
    `FaceEmbedding`, `LivenessResult`, `DocumentField`,
    `DocumentVerificationResult`, `PlateRecognitionResult`,
    `BluetoothAnomaly`.
  - Contracts — `IComputerVisionRuntime`, `IFaceDetector`,
    `IFaceEmbedder`, `IFaceLivenessDetector`, `IDocumentVerifier`,
    `IPlateRecognizer`, `IBluetoothAnomalyDetector`.
  - Null implementations — fail-closed defaults for every contract
    (`Null*` singletons / `new NullFaceEmbedder(dim)` for the
    parameterised case). Liveness + DocumentVerifier return
    `IsLive: false` / `IsValid: false` with explanatory warnings so
    nothing "passes" on absence-of-backend.

### Versions

All 9 packages bumped uniformly to **2.2.0**: Core / Inference /
Hosting / Hosting.InferenceBridge / Inference.Server /
Embeddings.Local / Skills / AetherNet / **Vision (new)**.

### Tests

8 new contract tests; full suite passes on net9.0 + net10.0.

---

## [2.1.0] — 2026-06-17

**"Native lift + HNSW (managed half)"** — ships every item that has
landed without native mnnbridge C++ work. The native-attention items
(RT-01 / RT-03 / RT-05) and RT-14 airllm move to **2.1.1**, which gates
on a focused mnnbridge cross-build session. The catalog additions
(Qwen3-Coder / DeepSeek-Coder-V2-Lite) gate on the recalibrator + bundle
downloads and ship in **2.1.2** when both finish.

### Added

- **RT-07 Predictive warmup pool.** New `CircleAI.Hosting.Warmup`
  namespace:
  - `IRequestPredictor` + `ArrivalForecast` record (probability /
    expected count / confidence).
  - `HistogramRequestPredictor` — per-minute EWMA over rolling 7-day
    window; Poisson-tail probability; confidence rises with sample
    count.
  - `PredictiveWarmupOptions` — Enabled / PollInterval / ForecastWindow
    / WarmupThreshold / MinTimeBetweenWarmups.
  - `PredictiveWarmupController` — background loop polls the predictor
    every 30 s by default; when `ProbabilityOfArrival × Confidence`
    clears the threshold, calls `IAIService.PrewarmAsync`. Throttled
    by `MinTimeBetweenWarmups`. All local-only — no telemetry, no
    upload.
  - `IAIService.PrewarmAsync` — new method with default impl that
    calls `StartAsync`; concrete `AIService` overrides to re-run the
    existing warm-up generation when already started.

- **RT-09b turbovec HNSW backend — 7 of 8 RIDs shipped.** Native
  `turbovecbridge` cdylib now ships for:
  - `win-x64` (MinGW, since 2.0.0)
  - `osx-arm64` (MacInCloud, since 2.0.1)
  - `osx-x64` (MacInCloud, since 2.0.1)
  - `linux-x64` (.201, this release — patched away the
    optional OpenBLAS dep)
  - `ios-arm64` (MacInCloud + Xcode iOS SDK, this release)
  - `android-arm64` (MacInCloud + NDK r26d, this release)
  - `android-x64` (MacInCloud + NDK r26d, this release)
  
  Only `linux-arm64` remains — pending an ARM Linux box / qemu-user
  setup. Ships in **2.1.1**.

### Carries forward

- 2.0.3 Tools.Catalog contract skeleton (`IToolDescriptor` /
  `IToolCatalog` / `IToolProvider` / `IToolExecutor` /
  `InMemoryToolCatalog`) — pattern-port from composio under Apache 2.0.
- 2.0.2 skill-pack auto-import (~2,090 hosted skills across 6
  default-enabled packs).
- 2.0.1 SkillPackLoader + Generative UI plug point + Mesh capability
  discovery v1.
- 2.0.0 RT-04 brownout + RT-08 fallback chain + RT-09 embeddings store.

### Deferred (no scope cuts — just sequencing)

| Item | New target | Reason |
|---|---|---|
| RT-01 Tiered KV cache | 2.1.1 | Needs C++ in `native/mnn-bridge/src/mnnbridge.cpp` |
| RT-03 mmap weight loading | 2.1.1 | Needs C++ patch to `MNN::Express::Module::load` |
| RT-05 Speculative decoding | 2.1.1 | New mnnbridge entrypoint required |
| RT-14 airllm layer-stream | 2.1.1 | Algorithmic port + native MNN extension |
| shard pattern-port (RT-01 alt) | 2.1.1 | Same MNN attention-path work |
| Catalog: Qwen3-Coder / DeepSeek-Coder-V2-Lite / Qwen3-Draft | 2.1.2 | Recalibrator runs + multi-GB bundle downloads |
| Turbovec `linux-arm64` | 2.1.1 | Needs ARM Linux host or qemu-user (sudo blocked on .201) |

### Versions

All 8 packages bumped uniformly to **2.1.0**. Native `turbovecbridge`
cdylib unchanged from 2.0.x (still ABI v1).

### Tests

29 new tests across the 2.0.x → 2.1.0 ladder (12 SkillPack* + 8
JsonRender + 8 MeshCapabilityRegistry + 5 SkillPackAutoImporter + 7
PredictiveWarmup + 7 InMemoryToolCatalog + others). Full suite passes
on net9.0 + net10.0.

---

---

## [2.0.0] — 2026-06-16

The first major bump in the runtime-2.0 programme. 2.0.0 lands the managed
side of three "cheap-phone tier" features: a fallback chain across the
embedded model catalog, brownout hot-swap under memory pressure, and an
on-device embeddings store with built-in RAG primitives. The remaining
runtime-2.0 features (RT-01 tiered KV, RT-03 mmap, RT-05 speculative decode,
RT-10 LoRA) need native mnnbridge cross-builds and ship in **2.1.0** once
those binaries are in.

### Added

- **RT-08 Multi-tier fallback chain.** `ModelEntry` gains `FallbackModelId`
  (chain-head pointer) and `MemoryHintBytes` (RAM estimate for brownout
  sizing). `IModelSelector` exposes `ChainFor(headModelId)` returning
  `[head, smaller, smaller, …]`; `DeviceAwareModelSelector` walks the
  registry transitively with self-/cycle-break. The embedded catalog ships
  the chain stamped across both Qwen3 (14B → 8B → 4B → 1.7B → 0.6B) and
  Qwen2.5 (7B → 3B → 1.5B → 0.5B) families with per-entry `QualityRank`
  and `MemoryHintBytes`.

- **RT-04 Adaptive brownout under pressure.** New `IMemoryPressureSource`
  contract surfaces a coarse 3-level pressure signal (Normal/Trim/Critical)
  with `Current` + `Subscribe(handler)`; `NullMemoryPressureSource` is the
  default no-op and `ManualMemoryPressureSource` is the test-/hosting-driven
  implementation. `AIService` gains a new constructor overload that takes
  the source and a public `BrownoutAsync(BrownoutReason)` method: it
  cancels in-flight generations, disposes the current generator, resolves
  the next entry in the chain, and reloads. `IAIObserver.OnBrownoutAsync`
  fires after a successful swap.

- **RT-09 Embeddings-as-a-Service.** New package
  `CircleAI.Embeddings.Local` ships `ICircleEmbeddingStore` (add / remove
  / search by text or vector / save / load) plus `IEmbeddingEncoder`
  (bring-your-own dense encoder) and the default
  `InMemoryEmbeddingStore` (brute-force cosine, TurboQuant-compressed
  payload at 4 bits/dim ~ 8× shrink vs FP32, durable single-file format).
  HNSW backend is on the 2.1.0 roadmap.

### Changed

- All packages bumped to **2.0.0**:
  CircleAI.Core / CircleAI.Inference / CircleAI.Hosting /
  CircleAI.Hosting.InferenceBridge / CircleAI.Inference.Server, plus the
  new CircleAI.Embeddings.Local 2.0.0.

### Compatibility

- Public-surface additions are non-breaking. Existing callers compile and
  run unchanged. The new `BrownoutAsync` and `ChainFor` default-impl
  patterns guarantee 1.7.0 consumers keep working.
- Native mnnbridge ABI is unchanged from 1.2.0; no new RIDs needed for
  2.0.0.

### Roadmap (2.1.0 — native-backed features)

These items are tracked but require the mnnbridge cross-build that does
not ship in 2.0.0:

- RT-01 Tiered KV cache (FP16 recent / TQ3 mid / TQ2 cold).
- RT-03 mmap weight loading.
- RT-05 Speculative decoding with curated draft models.
- RT-10 On-device LoRA personalisation.
- RT-07 Predictive warmup, RT-12 Mesh-offload v1 — managed work scheduled
  for 2.0.x point releases.

---

## [1.7.0] — 2026-06-13

The first release of the runtime-2.0 programme. 1.7.0 lands three features
that make conversations on cheap phones feel like a flagship-tier app.

### Added

- **RT-02 Live snapshot / restore.** `IChatGenerator.SaveSessionAsync(path)`
  + `LoadSessionAsync(path)` round-trip a compressed KV snapshot to disk.
  MAUI hosting wires `OnPaused` → snapshot automatically. Default
  implementations return `false` so non-MNN generators keep working.
- **RT-06 Cross-session prefix cache.** `GenerationOptions.UsePrefixCache`
  + `PrefixCacheService`: system-prompt prefill is snapshotted on first
  use, reloaded on every subsequent chat with the same `(model_id,
  system_prompt)` SHA-256. First-token latency drops to ~150 ms on a
  warm cache. Stored under `%LOCALAPPDATA%/CircleAI/prefix-cache/` with
  LRU eviction at 500 MB.
- **RT-11 Power-budget API.** New `PowerBudget` enum
  (`None|Low|Normal|High`) on `GenerationOptions.Budget`. The runtime
  maps the budget to a max-tokens cap, preferred KV mode, and (eventually)
  smaller model in the chain. `PowerBudgetPolicy.Resolve` auto-downgrades
  Normal → Low below 15 % battery and reads thermal state. Surfaces to
  the 9 portable ports too (Python, TS, Go, Kotlin, Swift, Rust, C,
  HarmonyOS, Android).

### Changed

- CircleAI.Inference                1.6.0 → **1.7.0**
- CircleAI.Hosting.InferenceBridge  1.3.0 → **1.4.0**
- CircleAI.Inference.Server         1.4.0 → **1.5.0**

### Fixed

- (1.6.0 → 1.7.0 carry-forward) MNN P/Invoke ABI is now 5-arg with a
  function-pointer streaming callback, eliminating the
  `[DisableRuntimeMarshalling]` fatal stack-corruption (`0xC0000005`) seen
  on the first streamed token.
- Per-handle `SemaphoreSlim(1,1)` serialisation in `QwenTextGenerator` and
  `KimiVlGenerator` — `mnnbridge.h` declares concurrent calls UB.
- `mnn_llm_reset_session` is called before every generation so
  back-to-back chats no longer leak state.
- `<think>…</think>` is now routed through `MnnTokenRouter` and surfaced
  as a separate `reasoning_content` field (o1 / DeepSeek-style).
- `DrainRemainder` no-ops after a stop sequence fires, so `<|im_end|>` and
  `<|endoftext|>` never leak into emitted content.

### Compatibility

- All additions are default-impl back-compat; existing callers compile
  and run unchanged.
- Native mnnbridge ABI: 1.2.0 (unchanged).

---

## [1.6.0 and earlier]

See git history.
