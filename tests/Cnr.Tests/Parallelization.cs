using Xunit;

// Several of these tests start a real in-process server/listener (KbeListener, NativeEntry) and assert against
// process-global state that the production code legitimately keeps as a singleton: Stats and Log (and a few
// internal static test knobs such as KbeListener.GuildInitDelayMs and AtomicFile's fault hook). There is exactly
// one server per process in production, but xUnit runs test classes in parallel, and two tests setting or reading
// that state at once would race. Put every test in one assembly-wide collection so no two classes run
// concurrently: the cost is small and it removes this class of flakiness.
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
