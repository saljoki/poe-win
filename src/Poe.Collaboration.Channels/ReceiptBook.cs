using System.Security.Cryptography;
using System.Text.Json;

namespace Poe.Collaboration.Channels;

// One writer per transport account. The host provisions an operator-private local directory.
// Only the hash of each delivery identity and its expiry are persisted, before any action.
internal sealed class ReceiptBook : IDisposable
{
    const int Capacity=1024;
    readonly string path,temp;
    readonly FileStream lease;
    readonly record struct Snapshot(long Clock,Dictionary<string,long> Receipts);
    Snapshot data;
    bool faulted;

    internal static byte[] Hash(params string[] parts)=>SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts));

    internal ReceiptBook(string directory,Destination destination)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("A private absolute directory is required");
        var parent=new DirectoryInfo(directory);
        if (!parent.Exists) throw new DirectoryNotFoundException();
        for(var part=parent;part!=null;part=part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("Linked receipt directory");
        string name=Convert.ToHexStringLower(Hash(destination.Channel.ToString(),destination.Account));
        path=Path.Combine(parent.FullName,name+".json");temp=path+".next";
        foreach(string file in new[]{path,temp,path+".lock"}) CheckFile(file);
        bool fresh;
        try {lease=new FileStream(path+".lock",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);fresh=true;}
        catch(IOException) when(File.Exists(path+".lock"))
        {lease=new FileStream(path+".lock",FileMode.Open,FileAccess.ReadWrite,FileShare.None);fresh=false;}
        try
        {
            using var stream=OpenExisting(path);
            if(stream==null)
            {
                // An interrupted initial write is ambiguous. Do not start a new receipt history in its place.
                if(!fresh || File.Exists(temp)) throw new InvalidDataException("Incomplete channel receipt initialization");
                data=new(0,[]);Save(data);
            }
            else
            {
                if(stream.Length is 0 or >131072) throw new InvalidDataException("Invalid receipt file size");
                data=JsonSerializer.Deserialize<Snapshot>(stream,new JsonSerializerOptions{AllowDuplicateProperties=false,UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,RespectRequiredConstructorParameters=true});
                if(data.Clock<0 || data.Receipts==null || data.Receipts.Count>Capacity ||
                   data.Receipts.Any(x=>x.Key.Length!=64 || !x.Key.All(c=>char.IsAsciiDigit(c)||c is >='a' and <='f') || x.Value<data.Clock || x.Value-data.Clock>RoomChannel.MaxAgeSeconds+RoomChannel.MaxSkewSeconds))
                    throw new InvalidDataException("Invalid receipt file");
            }
        }
        catch {lease.Dispose();throw;}
    }

    static FileStream? OpenExisting(string file)
    {
        try {return File.OpenRead(file);} catch(FileNotFoundException){return null;}
    }
    static void CheckFile(string file)
    {
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint|FileAttributes.Directory))!=0) throw new IOException("Invalid channel state file");
        }
        catch(FileNotFoundException){}
    }
    internal ChannelResult? Claim(string key,long issued,long now)
    {
        if(faulted || now<data.Clock) return ChannelResult.Unavailable;
        if(data.Receipts.TryGetValue(key,out long expiry) && expiry>=now) return ChannelResult.Duplicate;
        var current=data.Receipts.Where(e=>e.Value>=now).ToDictionary();
        if(current.Count>=Capacity) return ChannelResult.Unavailable;
        current.Add(key,issued+RoomChannel.MaxAgeSeconds);
        var updated=new Snapshot(now,current);
        // An ambiguous disk failure disables this instance until the operator reopens it.
        try {Save(updated);} catch(IOException){faulted=true;throw;} catch(UnauthorizedAccessException){faulted=true;throw;}
        data=updated;return null;
    }
    void Save(Snapshot snapshot)
    {
        CheckFile(temp);
        using(var stream=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None))
        {JsonSerializer.Serialize(stream,snapshot);stream.Flush(true);}
        File.Move(temp,path,true);
    }
    public void Dispose()=>lease.Dispose();
}
