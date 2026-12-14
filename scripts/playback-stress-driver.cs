using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

Environment.SetEnvironmentVariable("TV_DATA_ROOT", Path.Combine(args[0], "profile"));
var checks = 0;
await PlaybackStabilityRegressions.RunAsync(args[1], args[0], int.Parse(args[2], CultureInfo.InvariantCulture), (condition, label) =>
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
    checks++;
}, args.Contains("automatic"), hardwareDecoding: args.Contains("hardware") && !args.Contains("software"),
    decodeToMemory: args.Contains("decode-to-memory"));
Console.WriteLine($"{checks} playback stress checks passed");
