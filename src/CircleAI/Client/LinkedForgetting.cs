// LinkedForgetting.cs
//
// The service's half of "Forget me", from the app that was asked.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;

namespace CircleAI.Client;

/// <summary>What the service holds about the person, and what this app still held of the conversation with it.</summary>
public sealed class LinkedForgetting(LinkedBrain brain) : IForgets
{
    /// <inheritdoc />
    public string Holds => LinkedBrain.WhatItWasTold;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ForgetEverythingAsync(CancellationToken ct = default) => brain.ForgetEverythingAsync(ct);
}
