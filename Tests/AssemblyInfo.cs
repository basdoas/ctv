using Xunit;

// Several tests intentionally exercise process-wide config, cwd, and session state.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
