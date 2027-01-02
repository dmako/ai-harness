using Harness.Collect;
using Harness.Infrastructure.Processes;

RedirectedStreams.UseUtf8();
return await CollectApplication.RunAsync(args);
