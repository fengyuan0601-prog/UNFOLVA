// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Ideorin.Archiver.Core;

if (args.Length != 5) throw new ArgumentException("Usage: soak <isolated payload> <fixtures> <expected.json> <result root> <minutes>");
string payload=Path.GetFullPath(args[0]), fixtures=Path.GetFullPath(args[1]), expectedPath=Path.GetFullPath(args[2]), root=Path.GetFullPath(args[3]);
if (!root.StartsWith(@"E:\CHATGPT\",StringComparison.OrdinalIgnoreCase) || Directory.Exists(root)) throw new ArgumentException("Use a fresh task-owned result directory on E.");
double minutes=double.Parse(args[4],System.Globalization.CultureInfo.InvariantCulture);
if (minutes<1 || minutes>240) throw new ArgumentOutOfRangeException(nameof(minutes));
Directory.CreateDirectory(root);
string temp=Path.Combine(root,"temp");Directory.CreateDirectory(temp);Environment.SetEnvironmentVariable("TEMP",temp);Environment.SetEnvironmentVariable("TMP",temp);
string Hash(string file){using var stream=File.OpenRead(file);return Convert.ToHexString(SHA256.HashData(stream));}
var bindings=new[]{"Archiver.Core.dll","SharpCompress.dll","Ideorin.Archiver.Worker.exe","Ideorin.Archiver.Worker.dll","engine/7za.exe"}.ToDictionary(x=>x,x=>Hash(Path.Combine(payload,x)));
using var expected=JsonDocument.Parse(File.ReadAllText(expectedPath));
var tarEntries=expected.RootElement.GetProperty("tarEntries").EnumerateArray().ToArray();
var files=tarEntries.Where(x=>x.GetProperty("type").GetString()!="Directory").ToArray();
var cases=new[]{"中文说明.txt.gz","中文与空目录.tar.bz2","中文与空目录.tar.xz","中文与空目录.tar.zst"};
var sourceHashes=cases.ToDictionary(x=>x,x=>Hash(Path.Combine(fixtures,x)));
string bad=Path.Combine(fixtures,"损坏外层-截断.tar.xz"), traversal=Path.Combine(fixtures,"路径穿越-必须拒绝.tar.xz");
var engine=new ArchiveEngine(Path.Combine(payload,"engine","7za.exe"));
var samples=new List<object>();var failures=new List<string>();int cycles=0,operations=0;long lastSample=-1;int? warmHandles=null;long? warmPrivate=null;long peakPrivate=0;int peakHandles=0;
var watch=Stopwatch.StartNew();DateTimeOffset started=DateTimeOffset.Now;
string reportPath=Path.Combine(root,"soak.json");
void Require(bool value,string message){if(!value)throw new InvalidDataException(message);}
WorkerEvent Execute(ArchiveRequest request,CancellationToken token=default){operations++;return engine.Execute(request,_=>{},token);}
void Good(WorkerEvent e){Require(e.Success,"Unexpected result: "+e.Code+" "+e.Message);}
void Snapshot(bool complete){
    using var process=Process.GetCurrentProcess();process.Refresh();long privateBytes=process.PrivateMemorySize64;int handles=process.HandleCount;peakPrivate=Math.Max(peakPrivate,privateBytes);peakHandles=Math.Max(peakHandles,handles);
    if(cycles>=5 && warmHandles==null){warmHandles=handles;warmPrivate=privateBytes;}
    samples.Add(new{elapsedSeconds=watch.Elapsed.TotalSeconds,cycles,operations,privateBytes,workingSet=process.WorkingSet64,handles,managedBytes=GC.GetTotalMemory(false)});
    if(complete && warmHandles!=null){Require(handles<=warmHandles+128,"Handle growth exceeded 128 above warm baseline.");Require(privateBytes<=warmPrivate+384L*1024*1024,"Private memory growth exceeded 384 MiB above warm baseline.");}
    var report=new{started,recordedAt=DateTimeOffset.Now,complete,passed=complete&&failures.Count==0,requestedMinutes=minutes,elapsedSeconds=watch.Elapsed.TotalSeconds,cycles,operations,failures,bindings,sourceHashes,expectedSha256=Hash(expectedPath),peakPrivateBytes=peakPrivate,peakHandles,warmHandles,warmPrivateBytes=warmPrivate,forcedGarbageCollection=false,samples,scope="Repeated exact-runtime Core list/test/extract + damaged/path/cancel checks, isolated real Worker protocol, original hashes, output hashes and per-cycle temporary cleanup. Not GUI or unlimited-time proof."};
    string next=reportPath+".next";File.WriteAllText(next,JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));File.Move(next,reportPath,true);
}
try{
 while(watch.Elapsed<TimeSpan.FromMinutes(minutes)){
    foreach(string name in cases){
        string source=Path.Combine(fixtures,name);Good(Execute(new(){Archive=source}));Good(Execute(new(){Operation="test",Archive=source}));
        string destination=Path.Combine(root,"outputs",cycles.ToString("D5"),name);Good(Execute(new(){Operation="extract",Archive=source,Destination=destination}));
        if(name.EndsWith(".gz",StringComparison.Ordinal)){
            string output=Path.Combine(destination,"中文说明.txt");Require(File.Exists(output)&&Hash(output)=="CA88C89C95D64E2E08815952EDAC207CDA40DCC6A865593BF7BE1DDA901E0F3F","GZip output changed.");Require(Directory.GetFiles(destination,"*",SearchOption.AllDirectories).Length==1,"Unexpected GZip outputs.");
        }else{
            foreach(var file in files){string relative=file.GetProperty("path").GetString()!;string output=Path.Combine(destination,relative.Replace('/',Path.DirectorySeparatorChar));Require(File.Exists(output)&&Hash(output)==file.GetProperty("sha256").GetString(),"TAR output changed: "+relative);}
            Require(Directory.GetFiles(destination,"*",SearchOption.AllDirectories).Length==files.Length,"Unexpected TAR outputs.");
            foreach(var directory in tarEntries.Where(x=>x.GetProperty("type").GetString()=="Directory")) Require(Directory.Exists(Path.Combine(destination,directory.GetProperty("path").GetString()!)),"Missing TAR directory.");
        }
        Require(Hash(source)==sourceHashes[name],"Source archive modified.");
    }
    Require(!Execute(new(){Archive=bad}).Success,"Truncated stream reported success.");
    string unsafeTarget=Path.Combine(root,"rejected",cycles.ToString());Require(!Execute(new(){Operation="extract",Archive=traversal,Destination=unsafeTarget}).Success,"Traversal reported success.");Require(!File.Exists(Path.Combine(root,"rejected","outside.txt")),"Traversal escaped.");
    using(var cancel=new CancellationTokenSource()){cancel.Cancel();Require(Execute(new(){Archive=Path.Combine(fixtures,cases[1])},cancel.Token).Code=="cancelled","Pre-cancel was ignored.");}
    Require(!Directory.EnumerateFiles(temp,"*",SearchOption.AllDirectories).Any(),"Completed Core operation leaked a temporary file.");
    if(cycles%10==0){
        var start=new ProcessStartInfo(Path.Combine(payload,"Ideorin.Archiver.Worker.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};start.Environment["TEMP"]=temp;
        using var worker=Process.Start(start)!;var stderr=worker.StandardError.ReadToEndAsync();worker.StandardInput.WriteLine(JsonSerializer.Serialize(new ArchiveRequest{Operation="test",Archive=Path.Combine(fixtures,cases[2])},Protocol.Json));worker.StandardInput.Flush();var output=worker.StandardOutput.ReadToEndAsync();
        if(!worker.WaitForExit(30000)){worker.Kill(true);worker.WaitForExit();throw new TimeoutException("Own isolated test worker did not exit.");}
        string text=output.GetAwaiter().GetResult();stderr.GetAwaiter().GetResult();worker.StandardInput.Close();var terminal=text.Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(x=>JsonSerializer.Deserialize<WorkerEvent>(x,Protocol.Json)).LastOrDefault(x=>x?.Kind=="result");Require(worker.ExitCode==0&&terminal?.Success==true,"Real worker did not confirm success: "+terminal?.Code);operations++;
    }
    cycles++;if(watch.ElapsedMilliseconds/30000!=lastSample){lastSample=watch.ElapsedMilliseconds/30000;Snapshot(false);Console.WriteLine($"SOAK {watch.Elapsed.TotalMinutes:F1} min {cycles} cycles {operations} operations");}
    Thread.Sleep(200);
 }
 foreach(var pair in bindings)Require(Hash(Path.Combine(payload,pair.Key))==pair.Value,"Test runtime changed.");
 Snapshot(true);Console.WriteLine($"PASS actual {watch.Elapsed.TotalMinutes:F2} min, {cycles} cycles, {operations} operations");return 0;
}catch(Exception ex){failures.Add(ex.GetType().Name+": "+ex.Message);try{Snapshot(false);}catch{}Console.Error.WriteLine(ex);return 1;}
