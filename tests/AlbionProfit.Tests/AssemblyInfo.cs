using Xunit;

// Many suites mutate process-wide AppServices/CaptureLog state and open real SQLite
// files in temp directories. Parallel classes race on those handles (file deletes fail
// with "used by another process") and on the static service locator. Running the suite
// serially is the deterministic fix; the StaticAppServices opt-out collection stays for
// documentation and for any future opt-in parallelism.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
