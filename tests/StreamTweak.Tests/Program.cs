using StreamTweak.Tests;

// StreamTweak's isolated regression tests (10.7.0). They run production code on synthetic files in
// a folder of their own under %TEMP%: no real configuration, no streaming server, no StreamTweak
// service, no administrator rights.
IsolationTests.RememberDefaults();

// A second process of ours, started by the tests about processes that meet on the same file.
if (args.Length == 5 && args[0] == "--worker")
    return args[1] == "serve" ? AppsJsonPipeTests.Worker(args) : AppsJsonFileTests.Worker(args);

var tests = new List<TestCase>();
tests.AddRange(IsolationTests.Cases());
tests.AddRange(AppsJsonFileTests.Cases());
tests.AddRange(AppsJsonPipeTests.Cases());
tests.AddRange(ServerInstallTests.Cases());

tests.AddRange(LibraryTests.Cases());
tests.AddRange(EpicLibraryTests.Cases());
tests.AddRange(SunshineSyncTests.Cases());
tests.AddRange(MicTests.Cases());

return Runner.Run(tests, args);
