// WhatIsFreedGoesBackTests.cs
//
// Freeing the engine's big buffers gives their memory back to the phone, there and then.
//
// ON THE P30 ON 2026-12-16 IT DID NOT. The brain let its layers go after three minutes with nobody asking, and said so:
// "RAM holds none of their 368 MB". Its process went on holding all of them - Android's allocator keeps what is freed
// until the process allocates again - and half a minute later the phone was writing those dead pages to its swap, 587 MB
// of it free and then none. The next question found the phone short, and read every layer from flash for every word.
//
// The kernel's call is Linux's, and these run on a PC: what is checked here is what it would be told.

using CircleAI.Inference.Managed.Store;
using Xunit;

namespace CircleAI.Tests;

// ALONE, because what is given back is listened for across the whole process, and every engine test frees buffers.
[Collection(nameof(TheEngineAloneCollection))]
public sealed class WhatIsFreedGoesBackTests : IDisposable
{
    private const int Mb = 1 << 20;

    private readonly List<(nint At, long Bytes)> _told = [];

    public WhatIsFreedGoesBackTests() => FlashFile.GivingBackForTest = (at, bytes) => _told.Add((at, (long)bytes));

    public void Dispose() => FlashFile.GivingBackForTest = null;

    [Fact]
    public unsafe void A_big_buffer_goes_back_when_it_is_freed()
    {
        var layer = FlashFile.Allocate(16 * Mb);
        Assert.Empty(_told);

        FlashFile.Free(layer);

        Assert.Equal([((nint)layer, 16L * Mb)], _told);
    }

    // What is left of the last page may be the allocator's own, so it is not given away.
    [Fact]
    public unsafe void Only_whole_pages_of_it_go_back()
    {
        var buffer = FlashFile.Allocate(3 * Mb + 100);

        FlashFile.Free(buffer);

        Assert.Equal([((nint)buffer, 3L * Mb)], _told);
    }

    [Fact]
    public unsafe void Each_goes_back_once_and_at_its_own_size()
    {
        var big = FlashFile.Allocate(2 * Mb);
        var bigger = FlashFile.Allocate(5 * Mb);

        FlashFile.Free(bigger);
        FlashFile.Free(big);

        Assert.Equal([((nint)bigger, 5L * Mb), ((nint)big, 2L * Mb)], _told);
    }

    // A SMALL BUFFER IS LEFT TO THE ALLOCATOR - and one that lands where a big one lay is not taken for it: its
    // neighbours would be emptied with it.
    [Fact]
    public unsafe void A_small_buffer_is_not_given_back_whatever_lay_there_before()
    {
        FlashFile.Free(FlashFile.Allocate(2 * Mb));
        _told.Clear();

        var small = new byte*[64];
        for (var i = 0; i < small.Length; i++) small[i] = FlashFile.Allocate(FlashFile.Page);
        foreach (var buffer in small) FlashFile.Free(buffer);
        FlashFile.Free(null);

        Assert.Empty(_told);
    }
}
