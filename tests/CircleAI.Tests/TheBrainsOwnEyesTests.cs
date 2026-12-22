// TheBrainsOwnEyesTests.cs
//
// A Bonsai 2 brain reads a picture with a file of its own, and the phone fetches that file instead of keeping a picture
// model beside the brain.
//
// THE OWNER, 2026-12-16: "Yes, swap them". On the P30 SmolVLM failed three of three pictures that day, as it had failed every
// one since 2 November (OPEN-GAPS E32), while the file the 2B sees with - catalogued, planned and opened by code that worked -
// was never fetched by any phone: the assessor judged it as a model of its own, and no engine reads it as one. Written from
// that, on that phone: 1.5 GB free of 113, its brain there, everything else refused for want of 10 GB.

using CircleAI.Assistant;
using CircleAI.Assistant.Lifecycle;
using CircleAI.Assistant.Requests;
using CircleAI.Core;
using CircleAI.Core.Models;
using CircleAI.Hosting;
using CircleAI.Inference;
using CircleAI.Inference.Managed;
using CircleAI.Inference.Managed.Gguf;
using Xunit;

namespace CircleAI.Tests;

[Collection(nameof(BrainSpeedCollection))]   // the brain is chosen by a rule that reads the speed this device measured
public sealed class TheBrainsOwnEyesTests : IDisposable
{
    private const string TwoB = "Ternary-Bonsai-2-2B";
    private const string ItsEyes = "Ternary-Bonsai-2-2B-Vision";
    private const string OtherEyes = "Ternary-Bonsai-2-9B-Vision";    // for a brain this phone does not have
    private const string OldEyes = "SmolVLM-256M-Instruct-MNN";

    private static readonly ModelEngine[] Shipped = [ModelEngine.Mnn, ModelEngine.Managed, ModelEngine.Onnx];

    private readonly ModelRegistryService _registry = new();
    private readonly string _store = Directory.CreateTempSubdirectory("own-eyes-").FullName;

    public TheBrainsOwnEyesTests() => BrainSpeed.Measured = _ => null;

    public void Dispose()
    {
        BrainSpeed.Measured = null;
        _registry.Dispose();
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static DeviceProbe P30(double freeGb = 1.5) =>
        new(RamAvailableBytes: 1_196_892_000, StorageFreeBytes: (long)(freeGb * 1e9), Gpu: GpuKind.None,
            CpuCores: 8, Thermal: ThermalClass.Active, Connectivity: Connectivity.Online)
        { RamTotalBytes = 3_867_152_384, StorageTotalBytes = 113_170_432_000, BrainsReadFromFlash = true };

    private static DeviceProbe Roomy() =>
        new(RamAvailableBytes: 12_000_000_000, StorageFreeBytes: 200_000_000_000, Gpu: GpuKind.None,
            CpuCores: 8, Thermal: ThermalClass.Passive, Connectivity: Connectivity.Online)
        { RamTotalBytes = 16_000_000_000, StorageTotalBytes = 256_000_000_000 };

    // The whole catalogue, as a phone has it, with these models on the device.
    private SqliteModelCatalog Catalogue(params string[] here)
    {
        var cat = new SqliteModelCatalog("Data Source=:memory:");
        foreach (var row in _registry.AllModels) cat.Upsert(row);
        foreach (var name in here) cat.SetInstalled(name, true);
        return cat;
    }

    private static bool Runs(IModelCatalog cat, string name) => cat.AllAssessed().Single(a => a.Entry.Name == name).Compatible;

    // ---- the one exception to the 10 GB ----

    [Fact]
    public void On_a_full_phone_the_file_of_the_brain_that_is_there_runs_and_nothing_else_gets_past_the_ten_gigabytes()
    {
        using var cat = Catalogue(TwoB);
        new DeviceModelAssessor(cat, Shipped).Assess(P30());

        Assert.Equal([TwoB, ItsEyes], cat.AllAssessed().Where(a => a.Compatible).Select(a => a.Entry.Name).Order(StringComparer.Ordinal));
        Assert.False(Runs(cat, OtherEyes));
        Assert.False(Runs(cat, OldEyes));
    }

    [Theory]
    [InlineData(0.85, false)]   // the file is 365 MB, and the phone keeps half a gigabyte
    [InlineData(0.95, true)]
    public void It_must_still_have_room_to_land(double freeGb, bool runs)
    {
        using var cat = Catalogue(TwoB);
        new DeviceModelAssessor(cat, Shipped).Assess(P30(freeGb));
        Assert.Equal(runs, Runs(cat, ItsEyes));
    }

    [Fact]
    public void A_phone_without_the_brain_is_not_let_past_the_ten_gigabytes_for_its_file_and_one_with_room_is()
    {
        using var full = Catalogue();
        new DeviceModelAssessor(full, Shipped).Assess(P30());
        Assert.False(Runs(full, ItsEyes));

        using var roomy = Catalogue();
        new DeviceModelAssessor(roomy, Shipped).Assess(Roomy());
        Assert.True(Runs(roomy, ItsEyes));       // a first run plans it behind its brain
    }

    // ---- what is fetched ----

    [Fact]
    public void A_full_phone_with_its_brain_fetches_the_file_it_sees_with_and_nothing_more()
    {
        Whole(TwoB);
        using var cat = Catalogue(TwoB);
        new DeviceModelAssessor(cat, Shipped).Assess(P30());
        using var loader = new BundleModelLoader(_store, _registry);

        string[] Planned() => [.. FirstRun.Plan(_registry, loader, P30(), speech: false, declined: ModelOffer.NotWorthOffering(cat),
                                                engines: Shipped, proven: id => id == TwoB).Select(s => s.Model.Name)];
        Assert.Equal([ItsEyes], Planned());

        Whole(ItsEyes);
        Assert.Empty(Planned());
    }

    // The P30's own store that day: three brains, each with a picture file of its own, and all three have answered there.
    [Fact]
    public void Of_three_brains_it_is_the_one_that_talks_whose_eyes_are_fetched()
    {
        string[] brains = [TwoB, "Ternary-Bonsai-2-9B", "Ternary-Bonsai-2-27B"];
        foreach (var brain in brains) Whole(brain);
        using var cat = Catalogue(brains);
        new DeviceModelAssessor(cat, Shipped).Assess(P30());
        using var loader = new BundleModelLoader(_store, _registry);

        Assert.Equal([ItsEyes], FirstRun.Plan(_registry, loader, P30(), speech: false, declined: ModelOffer.NotWorthOffering(cat),
                                              engines: Shipped, proven: _ => true).Select(s => s.Model.Name));
    }

    [Fact]
    public void With_room_for_everything_the_old_picture_model_is_not_fetched_beside_a_brain_that_sees()
    {
        Whole(TwoB);
        Whole(ItsEyes);
        using var loader = new BundleModelLoader(_store, _registry);
        Assert.DoesNotContain(FirstRun.Plan(_registry, loader, Roomy(), speech: false, engines: Shipped, proven: id => id == TwoB),
                              s => s.Model.Name == OldEyes);
    }

    // ---- what goes ----

    [Fact]
    public void The_old_picture_model_goes_once_the_brain_sees_and_not_before()
    {
        using var cat = Catalogue(TwoB, OldEyes, "Piper-en_US-lessac-medium", "Granite-Embedding-107M-Multilingual");
        new DeviceModelAssessor(cat, Shipped).Assess(P30());
        cat.RecordLoad(TwoB);
        Assert.Empty(CatalogueHousekeeping.Plan(cat));                        // its only eyes

        cat.SetInstalled(ItsEyes, true);
        var going = Assert.Single(CatalogueHousekeeping.Plan(cat));
        Assert.Equal(OldEyes, going.Id);
        Assert.Equal("Ternary-Bonsai-2-2B sees for itself here, with Ternary-Bonsai-2-2B-Vision", going.Reason);

        Assert.Empty(CatalogueHousekeeping.Plan(cat, keep: id => id == OldEyes));
    }

    [Fact]
    public void A_brain_that_has_never_loaded_here_replaces_nothing()
    {
        using var cat = Catalogue(TwoB, ItsEyes, OldEyes);
        new DeviceModelAssessor(cat, Shipped).Assess(P30());
        Assert.Empty(CatalogueHousekeeping.Plan(cat));
    }

    // ---- the file arrives after the brain has loaded ----

    [Fact]
    public void A_brain_that_found_no_file_as_it_loaded_sees_once_the_file_is_there()
    {
        using var brain = Toy("first");
        Assert.Null(brain.VisionTowerPath);

        var file = Path.Combine(_store, "first", "Toy-mmproj-Q8_0.gguf");
        File.WriteAllBytes(file, VisionTowerDiscoveryTests.Tower("Toy", projection: SyntheticQwen35.Embedding));
        Assert.True(brain.CanSee);
        Assert.Equal(file, brain.VisionTowerPath);
    }

    [Fact]
    public void It_looks_at_most_once_a_minute_and_never_where_it_was_told_there_is_none()
    {
        using var brain = Toy("second");
        using var told = Toy("third", tower: "");
        Assert.False(brain.CanSee);                                            // looked, and there was none

        foreach (var name in new[] { "second", "third" })
            File.WriteAllBytes(Path.Combine(_store, name, "Toy-mmproj-Q8_0.gguf"), VisionTowerDiscoveryTests.Tower("Toy", projection: SyntheticQwen35.Embedding));
        Assert.False(brain.CanSee);                                            // less than a minute ago
        Assert.False(told.CanSee);
    }

    // ---- what is said when a picture cannot be read ----

    [Fact]
    public void A_picture_nothing_here_can_read_is_not_answered_with_ask_me_again()
    {
        var failure = InProcessBrainWorker.Classify(new PictureNotReadException("MNN vision generation failed with code -6."), WorkPhase.Prefill, OldEyes, DateTimeOffset.UtcNow);
        Assert.Equal(FailureKind.PictureNotRead, failure.Kind);

        var said = AskSentences.For(failure.Kind);
        Assert.Equal(AskSentences.CannotReadPictures, said);
        Assert.DoesNotContain("again", said, StringComparison.OrdinalIgnoreCase);
    }

    // Every file of a model, at its catalogued length, taking no room on the disk.
    private void Whole(string name)
    {
        foreach (var file in _registry.GetLatestModel(name)!.BundleFiles!)
            SparseStore.Write(Path.Combine(_store, name, file.Name), file.SizeBytes);
    }

    private ManagedChatGenerator Toy(string folder, string? tower = null)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_store, folder)).FullName, "Toy-PTQ1_0.gguf");
        File.WriteAllBytes(path, SyntheticQwen35.Build(GgmlType.PTQ1_0, speaks: true));
        return ManagedChatGenerator.Load(path, new ManagedGeneratorOptions { ContextLength = 64, Threads = 2, PrimedStartDirectory = "", VisionTowerPath = tower });
    }
}
