// DeepInferenceWorkerService.cs
//
// THE DEEP BRAIN'S PROCESS (":inference2") - the second concurrent mind.
//
// The same worker as InferenceWorkerService, in a process of its own, so the floor's 2B and the
// deep brain's 27B can be resident at once - two lean slots: the 2B held in RAM, the 27B streaming
// its weights from flash. All the behaviour - OnBind, the binder, the single-model-per-process
// statics - is the base's; this only declares the second process. Android gives each process its
// own copy of those statics, so ":inference" holds the floor and ":inference2" holds the deep
// brain, each a single model, independently (InferenceWorkerService's "two brains don't fit" rule
// still holds WITHIN a process; the point is that there are now two processes).

using Android.App;

namespace CircleAI.Service.Droid.Inference;

/// <summary>Hosts the deep brain in the ":inference2" process; driven by a <see cref="WorkerConnection"/> bound to it.</summary>
[Service(Name = "ai.circle.DeepInferenceWorkerService", Process = ":inference2", Exported = false)]
public sealed class DeepInferenceWorkerService : InferenceWorkerService
{
    // Priority is set at the bind (WorkerConnection: BIND_WAIVE_PRIORITY). An app cannot write its own
    // /proc/self/oom_score_adj - SELinux denies it, only system_server may - so a "service band" middle
    // value (~400) is not reachable in-process; the bind flag is the one lever, and its lowest band is
    // WAIVE_PRIORITY's cached 925. Reaped-first-then-resumed is the behaviour; nothing to hold here.
}
