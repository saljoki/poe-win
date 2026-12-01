// Disposable, fixed-operation diagnostic. The child can only load the OS's bcrypt.dll.
// The broker creates children from its own protected binary with a fixed command line.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wincrypt.h>
#include <sddl.h>
#include <stdio.h>
#include <string>
#include <vector>
#include <memory>
#include <algorithm>

namespace {
using std::wstring;
using Bytes = std::vector<BYTE>;
struct Failure { const char* stage; DWORD error; };
void Check(bool ok, const char* stage) { if (!ok) throw Failure{stage,GetLastError()}; }
struct Handle {
    HANDLE h{};
    ~Handle() { if (h && h!=INVALID_HANDLE_VALUE) CloseHandle(h); }
    Handle() = default;
    Handle(const Handle&)=delete;
    Handle& operator=(const Handle&)=delete;
};
struct Local {
    void* p{};
    ~Local() { if (p) LocalFree(p); }
    Local()=default;
    Local(const Local&)=delete;
};
Bytes Info(HANDLE token,TOKEN_INFORMATION_CLASS kind) {
    DWORD size=0;
    GetTokenInformation(token,kind,nullptr,0,&size);
    Check(size>0 && size<65536,"token-size");
    Bytes result(size);
    Check(GetTokenInformation(token,kind,result.data(),size,&size),"token-info");
    return result;
}
wstring SidText(PSID sid) {
    Local text;
    Check(ConvertSidToStringSidW(sid,reinterpret_cast<LPWSTR*>(&text.p)),"sid-string");
    return static_cast<LPWSTR>(text.p);
}
void Security(const wstring& sddl,Local& value) {
    Check(ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(),SDDL_REVISION_1,&value.p,nullptr),"security-descriptor");
}
wstring PathOfSelf() {
    wchar_t path[MAX_PATH]{};
    DWORD size=GetModuleFileNameW(nullptr,path,MAX_PATH);
    Check(size>0 && size<MAX_PATH,"own-image");
    return path;
}
wstring KnownDir(UINT (WINAPI *getter)(LPWSTR,UINT)) {
    wchar_t path[MAX_PATH]{};
    UINT n=getter(path,MAX_PATH); Check(n && n<MAX_PATH,"system-directory"); return path;
}
// No user-supplied file names, environment lookups, crypto operations or diagnostics in the child.
struct Image {const wchar_t* flag; const wchar_t* file; const char* label;};
constexpr Image images[]={
    {L"--child-bcrypt",L"bcrypt.dll","bcrypt"},
    {L"--child-primitives",L"bcryptprimitives.dll","bcryptprimitives"},
    {L"--child-cryptbase",L"cryptbase.dll","cryptbase"}
};
int Child(const Image& image) {
    bool preloaded=GetModuleHandleW(image.file)!=nullptr;
    wchar_t dll[MAX_PATH]{};
    UINT n=GetSystemDirectoryW(dll,MAX_PATH);
    if (!n || n+wcslen(image.file)+2>MAX_PATH) return ERROR_BAD_PATHNAME;
    wcscat_s(dll,L"\\"); wcscat_s(dll,image.file);
    HMODULE h=LoadLibraryExW(dll,nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
    DWORD code=h ? ERROR_SUCCESS : GetLastError();
    if (h) FreeLibrary(h);
    return static_cast<int>(code | (preloaded ? 0x20000000u : 0u));
}
void ReadCredential(const wstring& root,Handle& primary) {
    Handle f;
    f.h=CreateFileW((root+L"\\private\\credential.dpapi").c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,nullptr);
    Check(f.h!=INVALID_HANDLE_VALUE,"open-fixture-secret");
    BYTE cipher[4096]; DWORD used=0;
    Check(ReadFile(f.h,cipher,sizeof(cipher),&used,nullptr) && used>0 && used<sizeof(cipher),"read-fixture-secret");
    DATA_BLOB input{used,cipher},output{};
    Check(CryptUnprotectData(&input,nullptr,nullptr,nullptr,nullptr,CRYPTPROTECT_UI_FORBIDDEN,&output),"unprotect-fixture-secret");
    bool valid=output.cbData>=2 && output.cbData%2==0 && !reinterpret_cast<wchar_t*>(output.pbData)[output.cbData/2-1];
    BOOL ok=valid && LogonUserW(L"PoeCngDiag",L".",reinterpret_cast<wchar_t*>(output.pbData),LOGON32_LOGON_INTERACTIVE,LOGON32_PROVIDER_DEFAULT,&primary.h);
    DWORD error=GetLastError();
    SecureZeroMemory(output.pbData,output.cbData); LocalFree(output.pbData);
    if (!ok) throw Failure{"logon-fixture-user",error};
}
void MakeToken(HANDLE primary,DWORD flags,bool privateDefault,PSID unique,PSID logon,
               const wstring& logonName,const wstring& uniqueName,Handle& target) {
    if (!flags) {
        Check(DuplicateTokenEx(primary,MAXIMUM_ALLOWED,nullptr,SecurityImpersonation,TokenPrimary,&target.h),"duplicate-token");
    } else {
        SID_AND_ATTRIBUTES sids[2]={{unique,0},{logon,0}};
        bool writeRestricted=(flags&WRITE_RESTRICTED)!=0;
        Check(CreateRestrictedToken(primary,flags,0,nullptr,0,nullptr,writeRestricted?2:0,writeRestricted?sids:nullptr,&target.h),"comparison-token");
    }
    if (!privateDefault) {
        // Keep even the new-token default DACL equal to the original account DACL.
        auto original=Info(primary,TokenDefaultDacl);
        Check(SetTokenInformation(target.h,TokenDefaultDacl,original.data(),static_cast<DWORD>(original.size())),"copy-original-default-dacl");
        return;
    }
    Local sd;
    Security(L"D:(A;;GA;;;SY)(A;;GA;;;"+logonName+L")(A;;GA;;;"+uniqueName+L")",sd);
    BOOL present=FALSE,def=FALSE; TOKEN_DEFAULT_DACL dacl{};
    Check(GetSecurityDescriptorDacl(sd.p,&present,&dacl.DefaultDacl,&def) && present,"default-dacl");
    Check(SetTokenInformation(target.h,TokenDefaultDacl,&dacl,sizeof(dacl)),"set-default-dacl");
}
struct Desktop {
    HWINSTA station{}; HDESK desktop{};
    ~Desktop() { if (desktop) CloseDesktop(desktop); if (station) CloseWindowStation(station); }
    wstring name;
    void Make(const wstring& logon,const wstring& unique) {
        Local descriptor;
        Security(L"D:P(A;;GA;;;SY)(A;;GRGWGX;;;"+logon+L")(A;;GRGWGX;;;"+unique+L")",descriptor);
        SECURITY_ATTRIBUTES attrs{sizeof(attrs),descriptor.p,FALSE};
        HWINSTA prior=GetProcessWindowStation();
        HDESK thread=GetThreadDesktop(GetCurrentThreadId());
        Check(prior && thread,"initial-desktop");
        name=L"PoeCngDiag-"+std::to_wstring(GetCurrentProcessId());
        station=CreateWindowStationW(name.c_str(),CWF_CREATE_ONLY,GENERIC_ALL,&attrs);
        Check(station!=nullptr,"create-private-station");
        Check(SetProcessWindowStation(station),"select-private-station");
        desktop=CreateDesktopW(L"Default",nullptr,nullptr,0,GENERIC_ALL,&attrs);
        DWORD result=GetLastError();
        Check(SetProcessWindowStation(prior) && SetThreadDesktop(thread),"restore-system-desktop");
        if (!desktop) throw Failure{"create-private-desktop",result};
        name+=L"\\Default";
    }
};
std::vector<wchar_t> Env(const wstring& work) {
    auto system=KnownDir(GetSystemDirectoryW), windows=KnownDir(GetWindowsDirectoryW);
    std::vector<wstring> vars{L"PATH="+system,L"SystemRoot="+windows,L"TEMP="+work,L"TMP="+work,L"WINDIR="+windows};
    std::vector<wchar_t> result;
    for (const auto& var:vars) {result.insert(result.end(),var.begin(),var.end());result.push_back(0);}
    result.push_back(0); return result;
}
struct JobAttrs {
    Handle job;
    std::vector<BYTE> buf;
    LPPROC_THREAD_ATTRIBUTE_LIST list{};
    JobAttrs() {
        job.h=CreateJobObjectW(nullptr,nullptr); Check(job.h!=nullptr,"create-job");
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{}; limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        Check(SetInformationJobObject(job.h,JobObjectExtendedLimitInformation,&limits,sizeof(limits)),"configure-job");
        SIZE_T len=0; InitializeProcThreadAttributeList(nullptr,1,0,&len);
        buf.resize(len); list=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(buf.data());
        Check(InitializeProcThreadAttributeList(list,1,0,&len),"init-attributes");
        Check(UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_JOB_LIST,&job.h,sizeof(job.h),nullptr,nullptr),"attach-job");
    }
    ~JobAttrs(){ if(list) DeleteProcThreadAttributeList(list); }
};
void Probe(HANDLE token,const char* variant,const Image& image,const wstring& app,const wstring& work,
           Desktop& desk,JobAttrs& job,std::vector<wchar_t>& env,FILE* report){
    STARTUPINFOEXW start{}; start.StartupInfo.cb=sizeof(start); start.StartupInfo.lpDesktop=desk.name.data(); start.lpAttributeList=job.list;
    auto cmd=L"\""+app+L"\" "+image.flag;
    PROCESS_INFORMATION info{};
    Check(CreateProcessAsUserW(token,app.c_str(),cmd.data(),nullptr,nullptr,FALSE,
          EXTENDED_STARTUPINFO_PRESENT|CREATE_UNICODE_ENVIRONMENT|CREATE_NO_WINDOW,env.data(),work.c_str(),&start.StartupInfo,&info),"start-fixed-probe");
    Handle process,thread; process.h=info.hProcess; thread.h=info.hThread;
    Check(WaitForSingleObject(process.h,12000)==WAIT_OBJECT_0,"probe-timeout");
    DWORD code; Check(GetExitCodeProcess(process.h,&code),"probe-exit");
    bool preloaded=(code&0xffff0000u)==0x20000000u;
    if (preloaded) code&=0xffffu;
    fprintf(report,"row token=%s image=%s pid=%lu preloaded=%u load=%lu\n",variant,image.label,info.dwProcessId,preloaded?1u:0u,code); fflush(report);
}
DWORD Device(const wchar_t* name,DWORD access) {
    Handle f; f.h=CreateFileW(name,access,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,nullptr,OPEN_EXISTING,0,nullptr);
    return f.h==INVALID_HANDLE_VALUE ? GetLastError() : 0;
}
void Endpoints(HANDLE token,const char* name,FILE* report) {
    Check(ImpersonateLoggedOnUser(token),"impersonate-for-device-open");
    struct Access {DWORD value;const char* name;};
    for (auto requested:{Access{GENERIC_READ,"read"},Access{GENERIC_WRITE,"write"},Access{GENERIC_READ|GENERIC_WRITE,"read-write"}}) {
        DWORD cng=Device(L"\\\\?\\GLOBALROOT\\Device\\CNG",requested.value);
        DWORD ksec=Device(L"\\\\?\\GLOBALROOT\\Device\\KsecDD",requested.value);
        fprintf(report,"endpoints token=%s access=%s CNG=%lu KsecDD=%lu\n",name,requested.name,cng,ksec);
    }
    Check(RevertToSelf(),"revert-device-probe");
    fflush(report);
}
int Matrix() {
    Handle broker; Check(OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&broker.h),"read-broker-identity");
    auto who=Info(broker.h,TokenUser);
    Check(IsWellKnownSid(reinterpret_cast<TOKEN_USER*>(who.data())->User.Sid,WinLocalSystemSid),"require-system");
    auto app=PathOfSelf();
    wchar_t pf[MAX_PATH]{}; auto n=GetEnvironmentVariableW(L"ProgramFiles",pf,MAX_PATH);
    Check(n>0 && n<MAX_PATH,"program-files");
    wstring root=wstring(pf)+L"\\PoeWinCngProbe", work=root+L"\\work";
    Check(!_wcsicmp(app.c_str(),(root+L"\\probe.exe").c_str()),"require-protected-fixture-image");
    FILE* raw=nullptr; Check(_wfopen_s(&raw,(root+L"\\private\\results.txt").c_str(),L"wx")==0,"create-report");
    std::unique_ptr<FILE,decltype(&fclose)> report(raw,fclose);
    try {
        Handle primary; ReadCredential(root,primary);
        auto user=Info(primary.h,TokenUser), logonGroups=Info(primary.h,TokenLogonSid);
        auto logons=reinterpret_cast<TOKEN_GROUPS*>(logonGroups.data()); Check(logons->GroupCount==1,"logon-sid");
        auto logon=logons->Groups[0].Sid; auto logonName=SidText(logon), userName=SidText(reinterpret_cast<TOKEN_USER*>(user.data())->User.Sid);
        Check(userName.rfind(L"S-1-5-21-",0)==0,"local-user");
        auto uniqueName=L"S-1-9-"+userName.substr(6); Local unique;
        Check(ConvertStringSidToSidW(uniqueName.c_str(),&unique.p),"unique-restriction");
        Desktop desktop; desktop.Make(logonName,uniqueName);
        JobAttrs job;
        auto minimal=Env(work);
        HKEY hk{}; LONG key=RegOpenKeyExW(HKEY_USERS,userName.c_str(),0,KEY_READ,&hk);
        if(key==ERROR_SUCCESS)RegCloseKey(hk);
        Check(key==ERROR_FILE_NOT_FOUND,"require-unloaded-fixture-hive");
        struct Variant {const char* name; DWORD flags; bool privateDefault;};
        const Variant variants[]={
            {"ordinary",0,false},
            {"ordinary-private-dacl",0,true},
            {"disable-privs",DISABLE_MAX_PRIVILEGE,false},
            {"disable-privs-private-dacl",DISABLE_MAX_PRIVILEGE,true},
            {"write-restricted",WRITE_RESTRICTED,false},
            {"write-restricted-private-dacl",WRITE_RESTRICTED,true},
            {"write-restricted-disable-privs",WRITE_RESTRICTED|DISABLE_MAX_PRIVILEGE,false},
            {"production",WRITE_RESTRICTED|DISABLE_MAX_PRIVILEGE,true}
        };
        for(const auto& v:variants) {
            Handle candidate; HANDLE used=primary.h;
            if (v.flags || v.privateDefault) {
                MakeToken(primary.h,v.flags,v.privateDefault,unique.p,logon,logonName,uniqueName,candidate);
                used=candidate.h;
            }
            for(const auto& image:images) Probe(used,v.name,image,app,work,desktop,job,minimal,report.get());
            Endpoints(used,v.name,report.get());
        }
        return 0;
    } catch (const Failure& e) {
        fprintf(report.get(),"failure stage=%s code=%lu\n",e.stage,e.error); return 1;
    }
}
}
int wmain(int argc,wchar_t** argv) {
    if(argc==2) for(const auto& image:images) if(!wcscmp(argv[1],image.flag)) return Child(image);
    if(argc==2 && !wcscmp(argv[1],L"--matrix")) { try { return Matrix(); } catch (...) {return 2;} }
    return 3;
}
