// The web head.
//
// Renders the shared pages on a server, then hands over to WebAssembly. Its
// IVoiceHost is the browser one - deliberately. A server-side synthesiser would
// make the button work by sending the text off the device, which is the promise
// the sample exists to demonstrate keeping.

using CircleAI.Assistant;
using CircleAI.Samples.Web.Components;
using CircleAI.Samples.Web.Client.Services;
using CircleAI.Samples.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddInteractiveWebAssemblyComponents();

// Device-specific services the shared UI depends on. The server registers the
// same honest answers the client does: this head is not a device.
builder.Services.AddSingleton<IFormFactor, ServerFormFactor>();
builder.Services.AddSingleton<IVoiceHost, BrowserVoiceHost>();
builder.Services.AddSingleton<IDeviceFacts, BrowserDeviceFacts>();
builder.Services.AddSingleton<ISpokenLanguage, BrowserSpokenLanguage>();
builder.Services.AddSingleton<IBrain, BrowserBrain>();

// What the circle can be asked to DO, as opposed to what Services lists. One
// instance: every voice button consults it, and two would be two answers.
// A BROWSER HAS NO DEVICE TO REACH. Registered rather than omitted so the
// capability can decline honestly in one place - ReadyAsync says "this can only
// play music on a phone" instead of the registry silently not offering it.
builder.Services.AddSingleton<IPlaysMedia, NoMediaPlayer>();

// Music is synthesised by CircleAI.Music, which a browser does not load. The
// screen reads Available and says so rather than offering a dead button.
builder.Services.AddSingleton<IMakesMusic, NoMusic>();

// A browser tab has no app-private folder to put somebody's meeting in, so it
// declines rather than appearing to save and losing it. Same reasoning as the
// default on CircleAISession.Transcripts.
builder.Services.AddSingleton<IKeepsTranscripts>(KeepsNoTranscripts.Instance);

builder.Services.AddSingleton(sp => CapabilityRegistry.For(
    sp.GetService<IBrain>(), sp.GetService<ISettings>(), sp.GetService<IPlaysMedia>()));
builder.Services.AddSingleton<ICareerInterview, BrowserCareer>();
builder.Services.AddSingleton<IJobSpecTailor, BrowserTailor>();
builder.Services.AddSingleton<ICareerArticulator, BrowserArticulator>();
builder.Services.AddSingleton<IWakeWord, BrowserWakeWord>();
builder.Services.AddSingleton<IWakePhrases, BrowserWakePhrases>();
builder.Services.AddSingleton<IShareTarget, BrowserShareTarget>();

// THE SAME STORE THE PHONE USES. No IRemembers here: a browser has nowhere to
// keep anything across sessions, so the store falls back to RemembersNothing
// and the loop runs with an empty long-term half rather than pretending.
builder.Services.AddConversationStore();
builder.Services.AddSingleton<ISettings, BrowserSettings>();
builder.Services.AddSingleton<ISetup, BrowserSetup>();
builder.Services.AddSingleton<IConversation, BrowserConversation>();
builder.Services.AddSingleton<IProfile, BrowserProfile>();
builder.Services.AddForgetMe();

// SETTINGS INJECTS THIS AND THIS HEAD NEVER REGISTERED IT, so opening Settings
// on the server head threw rather than rendered. The browser cannot hold a
// microphone in the background at all, which is exactly what BrowserResident-
// Assistant reports - Unsupported, in words - and reporting that is a different
// thing from not being resolvable.
builder.Services.AddSingleton<IResidentAssistant, BrowserResidentAssistant>();

// ONE MICROPHONE, SO ONE ANSWER TO WHAT IT IS DOING. Home's circle and the
// middle of the tab bar are the same control offered twice, and each used to keep
// its own copy of the phase - so a turn started from one left the other drawn
// idle. Scoped rather than singleton: on the server head that is one per circuit,
// and a singleton would show every visitor whoever spoke last.
builder.Services.AddScoped<VoiceMark>();

// The typed conversation (ChatThread). SCOPED HERE AND NEVER SHARED: this process draws pages for many
// people, and one thread between them would show each of them the others' questions.
builder.Services.AddScoped<ChatThread>();

// And what Transcribe has taken down, scoped for the same reason.
builder.Services.AddScoped<TranscribedSoFar>();

// WHAT IS ACTUALLY WIRED, as opposed to what is offered. The setup census
// counts downloads; this asks the runtime hooks and the real speech path
// whether they work. Scoped, because it holds no state worth sharing.
builder.Services.AddScoped<IWiringProbe, BrowserWiringProbe>();

// WHERE THE PHONE IS, WHICH IS NOT WHERE ITS OWNER IS FROM. The
// interpreter needs both: your language, and the language of the
// people around you.
builder.Services.AddSingleton<IWhereAmI, BrowserWhereAmI>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAntiforgery();
app.MapStaticAssets();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(
        typeof(CircleAI.Samples.Shared._Imports).Assembly,
        typeof(CircleAI.Samples.Web.Client._Imports).Assembly);

app.Run();
