using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Memory;

namespace MemoryScenarios;

// Synthetic C02/C05 projections and manual UTC day. Every operation uses the actual C08 assembly.
internal sealed record Session(string Project,string Room,string Agent,string Provider,int Clearance,bool Operator=false);
internal sealed record Source(string Id,string Project,string Room,int Version,string Text,SourceChannel Channel,
    int Classification,string? Recipient=null,bool AllowProjectSharing=false,string? VerifiedArtifactHash=null,string Author="alice",
    Visibility? VisibilityOverride=null);

internal sealed class MemoryFixture : IDisposable
{
    readonly string directory=Directory.CreateTempSubdirectory("poe-memory-").FullName;
    internal string PathToDb => Path.Combine(directory,"memory.db");
    internal int Today { get; set; }=1;
    internal ProjectMemory Service { get; private set; }
    internal MemoryFixture() => Service=Open();
    ProjectMemory Open() => new(PathToDb,()=>DateOnly.FromDayNumber(Today));
    internal static Guid Id(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0,16));
    internal static Room RoomFor(string project,string name,int clearance) => new(Id(name),Id(project),name,
        RoomMode.Roundtable,RoomState.Running,1,DateTimeOffset.UnixEpoch,[new(Id("alice"),"author"),new(Id("bob"),"reviewer")],
        RoomLimits.Pilot,(Classification)clearance,"fixture-v1",Visibility.Room,[Id("mock-a"),Id("mock-b")]);
    internal Guid Register(Session s)
    {
        var room=RoomFor(s.Project,s.Room,s.Clearance);
        return s.Operator ? Service.RegisterOperator(room,new(Id(s.Agent)),(Classification)s.Clearance) :
            Service.RegisterAgent(room,new(Id(s.Agent),Id(s.Provider),"synthetic",[],"fixture",true,Entitlement.Permitted),(Classification)s.Clearance);
    }
    internal void Observe(Source s)
    {
        var room=RoomFor(s.Project,s.Room,s.Classification);
        var message=new Message(Id(s.Id),room.RoomId,s.Version,SenderKind.Agent,Id(s.Author),s.Recipient is null?[]:[Id(s.Recipient)],
            MessageKind.Evidence,null,null,DateTimeOffset.UnixEpoch,s.Text,s.VerifiedArtifactHash is null?[]:[new(Id("artifact-id"),s.VerifiedArtifactHash)],
            "fixtureSource",s.VisibilityOverride??(s.Recipient is null?Visibility.Room:Visibility.Recipients));
        Service.Observe(room,message,s.Version,s.Channel,s.AllowProjectSharing);
    }
    internal long IndexedMatches(string term)
    {
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=PathToDb,Pooling=false }.ToString());
        db.Open(); using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT count(*) FROM words WHERE words MATCH $term"; cmd.Parameters.AddWithValue("$term",term);
        return (long)cmd.ExecuteScalar()!;
    }
    internal void ReopenAfterVacuum()
    {
        Service.Dispose();
        using (var db=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=PathToDb,Pooling=false }.ToString()))
        {
            db.Open(); using var cmd=db.CreateCommand(); cmd.CommandText="VACUUM"; cmd.ExecuteNonQuery();
        }
        Service=Open();
    }
    internal void Close() => Service.Dispose();
    internal void Reopen() => Service=Open();
    public void Dispose() { Service.Dispose(); Directory.Delete(directory,true); }
}
