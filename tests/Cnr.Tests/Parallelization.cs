using Xunit;

// Several of these tests start a real in-process server/listener (KbeListener, NativeEntry) and assert against
// process-global state that the production code legitimately keeps as a singleton: Ports.Kbe (the advertised
// baseapp port), Stats, and Log. There is exactly one server per process in production, so that global is
// written once; but xUnit runs test classes in parallel, and two listeners starting at once would race on
// Ports.Kbe (e.g. the loginapp test would advertise another test's port). Put every test in one assembly-wide
// collection so no two classes run concurrently: the suite runs in a couple of seconds, so the cost is
// negligible and it removes this class of flakiness.
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
