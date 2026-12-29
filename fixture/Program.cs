using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

var root = AppContext.BaseDirectory;
Directory.CreateDirectory(Path.Combine(root, "data"));
var marker = Path.Combine(root, "data", "seen.txt");
var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
File.WriteAllText(Path.Combine(root, "running-version.txt"), version);
File.AppendAllText(marker, $"started {version}\n");
Console.WriteLine($"fixture={version}; pid={Environment.ProcessId}; data={marker}");
using var done = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\StarCodeDevFixtureStop");
done.WaitOne(TimeSpan.FromMinutes(5));
