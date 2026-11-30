using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ideorin.Archiver.Core;
using SharpCompress.Readers;
using SharpGzip = SharpCompress.Compressors.Deflate.GZipStream;
using SystemGzip = System.IO.Compression.GZipStream;

if(args.Length != 2) throw new ArgumentException("Pass an E: report directory and the fixed upstream TestArchives directory.");
string reportRoot=Path.GetFullPath(args[0]), fixtures=Path.GetFullPath(args[1]);
if(!reportRoot.StartsWith(@"E:\",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Reports and generated fixtures must stay on E:");
Directory.CreateDirectory(reportRoot);
string runRoot=Path.Combine(reportRoot,"gzip-headers-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(runRoot);
Environment.SetEnvironmentVariable("TEMP",runRoot);
var engine=new ArchiveEngine(Path.Combine(reportRoot,"unused-create-engine.exe"));
var results=new List<object>();int failures=0;
async Task Check(string name,Func<Task> action){
    try{await action();results.Add(new{name,passed=true});Console.WriteLine("PASS "+name);}
    catch(Exception ex){failures++;results.Add(new{name,passed=false,error=ex.ToString()});Console.WriteLine("FAIL "+name+": "+ex.Message);}
}
void Assert(bool value,string message){if(!value)throw new Exception(message);}
void Good(WorkerEvent value)=>Assert(value.Success,value.Code+": "+value.Message);
string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
byte[] content=Encoding.UTF8.GetBytes("启匣有效单成员 GZip optional header regression\n");
byte[] tar;
using(var stream=new MemoryStream()){
    using(var writer=new TarWriter(stream,TarEntryFormat.Pax,true)){
        writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory,"空目录/"));
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile,"中文/说明.txt"){DataStream=new MemoryStream(content)});
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile,"empty.txt"){DataStream=new MemoryStream([])});
    }
    tar=stream.ToArray();
}
byte[] standard;
using(var stream=new MemoryStream()){
    using(var gzip=new SystemGzip(stream,System.IO.Compression.CompressionLevel.Optimal,true))gzip.Write(tar);
    standard=stream.ToArray();
}
byte[] Optional(byte[]? name,byte[]? comment,byte[]? extra=null,bool headerCrc=false){
    var bytes=new List<byte>(standard[..10]);bytes[3]=0;
    if(extra!=null){bytes[3]|=4;bytes.Add((byte)extra.Length);bytes.Add((byte)(extra.Length>>8));bytes.AddRange(extra);}
    if(name!=null){bytes[3]|=8;bytes.AddRange(name);bytes.Add(0);}
    if(comment!=null){bytes[3]|=16;bytes.AddRange(comment);bytes.Add(0);}
    if(headerCrc){
        bytes[3]|=2;uint crc=uint.MaxValue;
        foreach(byte b in bytes){crc^=b;for(int bit=0;bit<8;bit++)crc=(crc>>1)^((crc&1)!=0?0xedb88320u:0);}
        crc=~crc;bytes.Add((byte)crc);bytes.Add((byte)(crc>>8));
    }
    bytes.AddRange(standard[10..]);return bytes.ToArray();
}
var samples=new Dictionary<string,byte[]>{
    ["standard"]=standard,
    ["fname"]=Optional(Encoding.ASCII.GetBytes("payload.tar"),null),
    ["comment"]=Optional(null,Encoding.ASCII.GetBytes("single valid member")),
    ["fname-and-comment"]=Optional(Encoding.ASCII.GetBytes("payload.tar"),Encoding.ASCII.GetBytes("comment")),
    ["empty-optional-fields"]=Optional([],[]),
    ["multibyte-optional-fields"]=Optional(Encoding.UTF8.GetBytes("中文😀.tar"),Encoding.UTF8.GetBytes("注释🙂")),
    ["extra-name-comment"]=Optional(Encoding.ASCII.GetBytes("file.tar"),Encoding.ASCII.GetBytes("note"),[1,2,3,4,5]),
    ["all-optional-fields-with-valid-fhcrc"]=Optional(Encoding.ASCII.GetBytes("file.tar"),Encoding.ASCII.GetBytes("note"),[1,2,3,4,5],true)
};
foreach(var sample in samples){
    foreach(bool useAsync in new[]{false,true})await Check($"Library {(useAsync?"async":"sync")} raw header byte accounting: {sample.Key}",async()=>{
        using var input=new ChunkedNonSeekable(new MemoryStream(sample.Value));
        var options=new ReaderOptions{LeaveStreamOpen=true,ArchiveEncoding=new SharpCompress.Common.ArchiveEncoding{Default=Encoding.UTF8}};
        using var gzip=new SharpGzip(input,SharpCompress.Compressors.CompressionMode.Decompress,options);
        using var output=new MemoryStream();byte[] buffer=new byte[137];int read;
        if(useAsync){while((read=await gzip.ReadAsync(buffer,0,buffer.Length))!=0)await output.WriteAsync(buffer.AsMemory(0,read));}
        else{while((read=gzip.Read(buffer,0,buffer.Length))!=0)output.Write(buffer,0,read);}
        Assert(output.ToArray().SequenceEqual(tar),"Decoded content differs");
        Assert(gzip.Position+8==sample.Value.Length,$"Position omits optional bytes: position={gzip.Position}, length={sample.Value.Length}");
        if(useAsync)await gzip.DisposeAsync();else gzip.Dispose();
    });
    await Check("Product list/test/extract valid header: "+sample.Key,()=>{
        string file=Path.Combine(runRoot,sample.Key+".tar.gz"),dest=Path.Combine(runRoot,sample.Key+"-out");File.WriteAllBytes(file,sample.Value);string before=Hash(file);
        Good(engine.Execute(new(){Archive=file,MaxBytes=8388608},_=>{},default));
        Good(engine.Execute(new(){Operation="test",Archive=file,MaxBytes=8388608},_=>{},default));
        Good(engine.Execute(new(){Operation="extract",Archive=file,Destination=dest,MaxBytes=8388608},_=>{},default));
        Assert(File.ReadAllBytes(Path.Combine(dest,"中文","说明.txt")).SequenceEqual(content),"Product output differs");
        Assert(Directory.Exists(Path.Combine(dest,"空目录")),"Empty directory missing");Assert(new FileInfo(Path.Combine(dest,"empty.txt")).Length==0,"Empty file differs");
        Assert(Hash(file)==before,"Input changed");return Task.CompletedTask;
    });
}
foreach(var extension in new[]{".tar.gz",".tgz"})await Check("Valid fixed upstream FNAME member via product: "+extension,()=>{
    string file=Path.Combine(runRoot,"upstream"+extension),dest=Path.Combine(runRoot,"upstream"+extension+"-out");File.Copy(Path.Combine(fixtures,"Archives","Tar.tar.gz"),file);string before=Hash(file);
    // This fixed upstream TAR uses CP866 names (the product default for legacy headers is CP437).
    Good(engine.Execute(new(){Archive=file,CodePage=866,MaxBytes=8388608},_=>{},default));Good(engine.Execute(new(){Operation="test",Archive=file,CodePage=866,MaxBytes=8388608},_=>{},default));
    Good(engine.Execute(new(){Operation="extract",Archive=file,Destination=dest,CodePage=866,MaxBytes=8388608},_=>{},default));
    int count=0;foreach(var output in Directory.EnumerateFiles(dest,"*",SearchOption.AllDirectories)){
        string expected=Path.Combine(fixtures,"Original",Path.GetRelativePath(dest,output));Assert(File.Exists(expected)&&Hash(output)==Hash(expected),"Upstream output mismatch: "+output);count++;
    }
    Assert(count==3,"Unexpected upstream output count");Assert(Hash(file)==before,"Input changed");return Task.CompletedTask;
});
byte[] badCrc=(byte[])samples["fname-and-comment"].Clone();badCrc[^8]^=0x80;
byte[] badSize=(byte[])samples["fname-and-comment"].Clone();badSize[^4]^=0x80;
byte[] unfinished=standard[..10];unfinished[3]=8;
byte[] IncompleteHeader(byte flags,byte[] remainder){var header=standard[..10];header[3]=flags;return header.Concat(remainder).ToArray();}
var rejected=new Dictionary<string,byte[]>{
    ["two-members"]=samples["fname-and-comment"].Concat(standard).ToArray(),
    ["trailing-garbage"]=samples["fname-and-comment"].Concat(new byte[]{0x41,0x42,0x43}).ToArray(),
    ["trailing-zero"]=samples["fname-and-comment"].Concat(new byte[]{0}).ToArray(),
    ["bad-crc"]=badCrc,["bad-isize"]=badSize,
    ["truncated-trailer"]=samples["fname-and-comment"][..^1],
    ["unterminated-fname"]=unfinished.Concat(Encoding.ASCII.GetBytes("no terminator")).ToArray(),
    ["unterminated-fcomment"]=IncompleteHeader(16,Encoding.ASCII.GetBytes("no terminator")),
    ["header-truncated-extra-length"]=IncompleteHeader(4,[5]),
    ["header-truncated-extra-data"]=IncompleteHeader(4,[5,0,1,2]),
    ["header-truncated-fhcrc"]=IncompleteHeader(2,[0])
};
foreach(var sample in rejected.Where(s=>s.Key.StartsWith("unterminated-")||s.Key.StartsWith("header-truncated-")))
    foreach(bool useAsync in new[]{false,true})await Check($"Library {(useAsync?"async":"sync")} rejects header EOF: {sample.Key}",async()=>{
        bool refused=false;
        try{
            using var input=new ChunkedNonSeekable(new MemoryStream(sample.Value));
            using var gzip=new SharpGzip(input,SharpCompress.Compressors.CompressionMode.Decompress,new ReaderOptions{LeaveStreamOpen=true});
            if(useAsync)await gzip.CopyToAsync(Stream.Null);else gzip.CopyTo(Stream.Null);
        }catch(SharpCompress.Compressors.Deflate.ZlibException){refused=true;}
        Assert(refused,"Incomplete optional header was not rejected");
    });
foreach(var sample in rejected)await Check("Product still rejects invalid or unsupported GZip: "+sample.Key,()=>{
    string file=Path.Combine(runRoot,sample.Key+".tar.gz"),dest=Path.Combine(runRoot,sample.Key+"-out");File.WriteAllBytes(file,sample.Value);Directory.CreateDirectory(dest);string keep=Path.Combine(dest,"keep.txt");File.WriteAllText(keep,"original");string before=Hash(file);
    foreach(var operation in new[]{"list","test","extract"}){
        var result=engine.Execute(new(){Operation=operation,Archive=file,Destination=dest,MaxBytes=8388608},_=>{},default);
        Assert(!result.Success,"Incorrect success for "+operation);
    }
    Assert(File.ReadAllText(keep)=="original"&&Directory.GetFiles(dest,"*",SearchOption.AllDirectories).Length==1,"Rejected input changed output");
    Assert(Hash(file)==before,"Input changed");return Task.CompletedTask;
});
string library=typeof(SharpGzip).Assembly.Location,core=typeof(ArchiveEngine).Assembly.Location;
var report=new{runAt=DateTimeOffset.Now,runRoot,failures,results,libraryPath=library,librarySha256=Hash(library),libraryFileVersion=System.Diagnostics.FileVersionInfo.GetVersionInfo(library).FileVersion,corePath=core,coreSha256=Hash(core),unixLzwRetained=typeof(SharpGzip).Assembly.GetType("SharpCompress.Compressors.Lzw.LzwStream")!=null,scope="Targeted GZip header-byte regression; no format removal; product Core can be supplied unchanged via ProductionCorePath; valid FHCRC coverage does not claim header CRC validation (upstream only consumes it)"};
File.WriteAllText(Path.Combine(reportRoot,"gzip-header-regression.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
return failures==0?0:1;

sealed class ChunkedNonSeekable(Stream inner):Stream {
    public override bool CanRead=>true;public override bool CanWrite=>false;public override bool CanSeek=>false;
    public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
    public override int Read(byte[] b,int o,int c)=>inner.Read(b,o,Math.Min(3,c));
    public override int Read(Span<byte> b)=>inner.Read(b[..Math.Min(3,b.Length)]);
    public override Task<int> ReadAsync(byte[] b,int o,int c,CancellationToken token)=>inner.ReadAsync(b,o,Math.Min(3,c),token);
    public override ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken token=default)=>inner.ReadAsync(b[..Math.Min(3,b.Length)],token);
    public override void Flush(){}public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();public override void SetLength(long v)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int c)=>throw new NotSupportedException();
    protected override void Dispose(bool disposing){if(disposing)inner.Dispose();base.Dispose(disposing);}
}
