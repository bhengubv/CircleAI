// The WebAssembly client's entry point.
//
// Registers the browser's answers to the shared UI's two questions - which head
// am I, and can you speak - and hands the same Routes component the phone uses to
// the browser's renderer.

using CircleAI.Assistant;
using CircleAI.Samples.Web.Client.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

// Device-specific services the shared UI depends on. Each head answers for
// itself; the UI never asks what platform it is on directly.
builder.Services.AddSingleton<IFormFactor, BrowserFormFactor>();
builder.Services.AddSingleton<IVoiceHost, BrowserVoiceHost>();
builder.Services.AddSingleton<IDeviceFacts, BrowserDeviceFacts>();
builder.Services.AddSingleton<IAppPairing, BrowserAppPairing>();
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
builder.Services.AddSingleton<ISettings, BrowserSettings>();

// AND HERE TOO, BECAUSE THIS HEAD TAKES OVER FROM THE SERVER ONE. A
// registration present on the server and missing here is exactly how a
// component works until Blazor switches to WebAssembly and then crashes.
builder.Services.AddConversationStore();
builder.Services.AddSingleton<ISetup, BrowserSetup>();
builder.Services.AddSingleton<IConversation, BrowserConversation>();
builder.Services.AddSingleton<IProfile, BrowserProfile>();
builder.Services.AddForgetMe();
builder.Services.AddSingleton<IResidentAssistant, BrowserResidentAssistant>();

// ONE MICROPHONE, SO ONE ANSWER TO WHAT IT IS DOING. Home's circle and the
// middle of the tab bar are the same control offered twice, and each used to keep
// its own copy of the phase - so a turn started from one left the other drawn
// idle. Scoped rather than singleton: on the server head that is one per circuit,
// and a singleton would show every visitor whoever spoke last.
builder.Services.AddScoped<VoiceMark>();
builder.Services.AddScoped<ChatThread>();   // the typed conversation, for as long as this tab is open
builder.Services.AddScoped<TranscribedSoFar>();   // and what Transcribe has taken down

// WHAT IS ACTUALLY WIRED, as opposed to what is offered. The setup census
// counts downloads; this asks the runtime hooks and the real speech path
// whether they work. Scoped, because it holds no state worth sharing.
builder.Services.AddScoped<IWiringProbe, BrowserWiringProbe>();

// WHERE THE PHONE IS, WHICH IS NOT WHERE ITS OWNER IS FROM. The
// interpreter needs both: your language, and the language of the
// people around you.
builder.Services.AddSingleton<IWhereAmI, BrowserWhereAmI>();

await builder.Build().RunAsync();
