using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Several test classes swap process-wide state and restore it in a finally block:
/// AppServices service-locator fields, CaptureLog.ErrorSink and the shared
/// JournalStore.RebuildCommitHook seam. xUnit otherwise runs different classes in
/// parallel, so one class could overwrite another's static value mid-test (two flakes
/// in six full runs). An opt-out collection runs to completion before or after every
/// other collection - including the sibling RebuildCommitHook opt-out collection - so
/// none of these swappers overlap. Only classes that actually swap process-wide state
/// belong here; a class already in RebuildCommitHook is covered by that opt-out group.
/// </summary>
[CollectionDefinition("StaticAppServices", DisableParallelization = true)]
public sealed class StaticAppServicesCollection { }
