using System;
using AssetStudio.Fuzzing.Targets;

namespace AssetStudio.Fuzzing
{
    /// <summary>
    /// libFuzzer driver through SharpFuzz (opt-in build: -p:EnableSharpFuzz=true).
    /// Typical use (after `sharpfuzz AssetStudio.dll AssetStudioUtility.dll` instrumentation):
    ///   libfuzzer-dotnet --target_path=AssetStudio.Fuzzing --target_arg="--sharpfuzz containers" \
    ///       -dict=Corpus/dictionaries/containers.dict Corpus/containers
    /// </summary>
    public static class SharpFuzzEntry
    {
        public static int Run(string targetName)
        {
            var target = FuzzTargetRegistry.Get(targetName);
#if SHARPFUZZ
            SharpFuzz.Fuzzer.LibFuzzer.Run(span => FuzzEntryPoints.Run(target.Name, span));
            return Program.ExitOk;
#else
            Console.Error.WriteLine($"--sharpfuzz {target.Name}: this build has no SharpFuzz support. Rebuild with -p:EnableSharpFuzz=true, " +
                                    "or drive the same target through '--exec <target> <file|->' (AFL / libFuzzer fork mode).");
            return Program.ExitUsage;
#endif
        }
    }
}
