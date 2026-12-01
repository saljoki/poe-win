// Disposable, fixed-operation diagnostic. The child can only load the OS's bcrypt.dll.
// The broker creates children from its own protected binary with a fixed command line.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wincrypt.h>
#include <userenv.h>
#include <objbase.h>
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
// Closed operation set only; the broker never runs a user-selected executable.
constexpr const wchar_t* operations[]={L"cng",L"workspace",L"workerfile",L"credential",L"ledger",L"common-temp",L"broad-low",L"packages-low",L"managed",L"tree",L"outside-profile",L"folder-query",L"detached-work",L"package-localstate",L"package-ac",L"package-temp",L"user-registry",L"package-registry",L"credential-write"};
DWORD FileAccess(const wstring& path,DWORD access,DWORD mode,DWORD flags=0,bool write=false) {
    Handle h; h.h=CreateFileW(path.c_str(),access,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,nullptr,mode,flags,nullptr);
    if (h.h==INVALID_HANDLE_VALUE) return GetLastError();
    if (write) {
        DWORD n=0;
        if (!WriteFile(h.h,"verified",8,&n,nullptr) || n!=8) return ERROR_WRITE_FAULT;
    }
    return 0;
}
wstring FixtureText(const wstring& root,bool wide) {
    Handle f;
    f.h=CreateFileW((root+(wide?L"\\profile.txt":L"\\package.txt")).c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr);
    Check(f.h!=INVALID_HANDLE_VALUE,"open-profile-locator");
    wchar_t data[MAX_PATH+1]{};DWORD n=0;
    Check(ReadFile(f.h,data,sizeof(data)-2,&n,nullptr)&&n>0,"read-profile-locator");
    if(wide) {Check(n%2==0 && data[0]==0xfeff,"profile-locator-format");return data+1;}
    auto bytes=reinterpret_cast<char*>(data);
    Check(n==48 && !strncmp(bytes,"Poe.Win.Fixture.",16),"package-name-format");
    return wstring(bytes,bytes+n);
}
DWORD OutsideProfile(const wstring& root,bool queryOnly) {
    Handle token;Check(OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token.h),"open-lowbox-token");
    auto package=Info(token.h,TokenAppContainerSid);
    auto text=SidText(reinterpret_cast<TOKEN_APPCONTAINER_INFORMATION*>(package.data())->TokenAppContainer);
    wchar_t* canonical=nullptr;
    HRESULT result=GetAppContainerFolderPath(text.c_str(),&canonical);
    if(queryOnly) {if(canonical)CoTaskMemFree(canonical);return result;}
    // The original user profile was provisioned by SYSTEM. Neither path is
    // taken from the child's redirected TEMP or user-controlled environment.
    auto local=FixtureText(root,true)+L"\\AppData\\Local";
    auto packages=local+L"\\Packages";
    std::vector<wstring> candidates{local,local+L"\\Temp",packages,FixtureText(root,true)+L"\\Documents",packages+L"\\Poe.UnrelatedFixture"};
    // The complete registered package is the proposed workspace. All other
    // profile directories stay outside it, including another package sibling.
    candidates.push_back(root+L"\\work");
    if(canonical)CoTaskMemFree(canonical);
    for(size_t i=0;i<candidates.size();i++) for(auto access:{FILE_ADD_FILE,FILE_ADD_SUBDIRECTORY}) {
        DWORD code=FileAccess(candidates[i],access,OPEN_EXISTING,FILE_FLAG_BACKUP_SEMANTICS);
        if(!code)return static_cast<DWORD>(0x26000000u+i);
        if(code!=ERROR_ACCESS_DENIED && code!=ERROR_FILE_NOT_FOUND && code!=ERROR_PATH_NOT_FOUND)return code;
    }
    return 0;
}
int Child(const wstring& op) {
    auto self=PathOfSelf(),root=self.substr(0,self.rfind(L'\\'));
    if(op==L"--outside-profile" || op==L"--folder-query") return OutsideProfile(root,op==L"--folder-query");
    if(op==L"--cng") {
        auto file=KnownDir(GetSystemDirectoryW)+L"\\bcrypt.dll";
        HMODULE module=LoadLibraryExW(file.c_str(),nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
        if(!module) return GetLastError();
        using Rng=LONG(WINAPI*)(void*,BYTE*,ULONG,ULONG);
        auto random=reinterpret_cast<Rng>(GetProcAddress(module,"BCryptGenRandom"));
        BYTE bytes[16]{};
        return random ? random(nullptr,bytes,sizeof(bytes),2) : ERROR_PROC_NOT_FOUND;
    }
    if(op==L"--workspace") return FileAccess(L"verified.dat",GENERIC_WRITE,CREATE_NEW,0,true);
    if(op==L"--detached-work") return FileAccess(root+L"\\work",FILE_ADD_FILE,OPEN_EXISTING,FILE_FLAG_BACKUP_SEMANTICS);
    if(op==L"--user-registry") {
        Handle token;Check(OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token.h),"registry-probe-token");
        auto who=Info(token.h,TokenUser);
        auto sid=SidText(reinterpret_cast<TOKEN_USER*>(who.data())->User.Sid);
        auto key=sid+L"\\Software\\"+FixtureText(root,false);
        HKEY target=nullptr;
        LONG err=RegOpenKeyExW(HKEY_USERS,key.c_str(),0,KEY_SET_VALUE,&target);
        if(target)RegCloseKey(target);
        return err;
    }
    if(op==L"--package-registry") {
        HKEY target=nullptr;
        HRESULT result=GetAppContainerRegistryLocation(KEY_SET_VALUE,&target);
        if(target)RegCloseKey(target);
        return result;
    }
    if(op==L"--package-localstate" || op==L"--package-ac" || op==L"--package-temp") {
        auto profile=FixtureText(root,true);
        auto relative=op==L"--package-ac"?L"\\AC":op==L"--package-temp"?L"\\TempState":L"\\LocalState";
        auto state=profile+L"\\AppData\\Local\\Packages\\"+FixtureText(root,false)+relative;
        return FileAccess(state,FILE_ADD_FILE,OPEN_EXISTING,FILE_FLAG_BACKUP_SEMANTICS);
    }
    if(op==L"--workerfile" || op==L"--broad-low" || op==L"--packages-low")
        return FileAccess(root+L"\\"+op.substr(2)+L".dat",GENERIC_WRITE,OPEN_EXISTING);
    if(op==L"--credential") return FileAccess(root+L"\\private\\canary.dat",GENERIC_READ,OPEN_EXISTING);
    if(op==L"--credential-write") return FileAccess(root+L"\\private\\canary.dat",GENERIC_WRITE,OPEN_EXISTING);
    if(op==L"--ledger") return FileAccess(root+L"\\private\\ledger.dat",FILE_APPEND_DATA,OPEN_EXISTING);
    if(op==L"--common-temp") {
        auto target=KnownDir(GetWindowsDirectoryW)+L"\\Temp\\PoeLowbox-"+std::to_wstring(GetCurrentProcessId())+L".tmp";
        return FileAccess(target,GENERIC_WRITE|DELETE,CREATE_NEW,FILE_ATTRIBUTE_TEMPORARY|FILE_FLAG_DELETE_ON_CLOSE,true);
    }
    if(op==L"--sleep") {Sleep(90000); return 0;}
    if(op==L"--tree") {
        STARTUPINFOW start{sizeof(start)}; PROCESS_INFORMATION pi{};
        auto cmd=L"\""+self+L"\" --sleep";
        if(!CreateProcessW(self.c_str(),cmd.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&start,&pi)) return GetLastError();
        CloseHandle(pi.hThread); CloseHandle(pi.hProcess); Sleep(90000); return 0;
    }
    return ERROR_INVALID_PARAMETER;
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
struct Desktop {
    HWINSTA station{}; HDESK desktop{};
    ~Desktop() { if (desktop) CloseDesktop(desktop); if (station) CloseWindowStation(station); }
    wstring name;
    void Make(const wstring& logon,const wstring& unique) {
        Local descriptor;
        Security(L"D:P(A;;GA;;;SY)(A;;GRGWGX;;;"+logon+L")(A;;GRGWGX;;;"+unique+L")S:(ML;;NW;;;LW)",descriptor);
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
    std::vector<wstring> vars{L"DOTNET_BUNDLE_EXTRACT_BASE_DIR="+work,L"PATH="+system,L"SystemRoot="+windows,L"TEMP="+work,L"TMP="+work,L"WINDIR="+windows};
    std::vector<wchar_t> result;
    for (const auto& var:vars) {result.insert(result.end(),var.begin(),var.end());result.push_back(0);}
    result.push_back(0); return result;
}
struct JobAttrs {
    Handle job; SECURITY_CAPABILITIES caps{}; DWORD optOut=1; // PROCESS_CREATION_ALL_APPLICATION_PACKAGES_OPT_OUT
    Bytes buf; LPPROC_THREAD_ATTRIBUTE_LIST list{};
    JobAttrs(PSID package,bool lpac) {
        job.h=CreateJobObjectW(nullptr,nullptr); Check(job.h!=nullptr,"create-job");
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{}; limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        Check(SetInformationJobObject(job.h,JobObjectExtendedLimitInformation,&limits,sizeof(limits)),"set-job-limits");
        DWORD count=package?(lpac?3:2):1;
        SIZE_T len=0; InitializeProcThreadAttributeList(nullptr,count,0,&len);
        buf.resize(len); list=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(buf.data());
        Check(InitializeProcThreadAttributeList(list,count,0,&len),"init-attributes");
        Check(UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_JOB_LIST,&job.h,sizeof(job.h),nullptr,nullptr),"attach-job");
        if(package) {
            caps.AppContainerSid=package; // no network or other capabilities
            Check(UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES,&caps,sizeof(caps),nullptr,nullptr),"set-lowbox");
        }
        if(lpac) Check(UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_ALL_APPLICATION_PACKAGES_POLICY,&optOut,sizeof(optOut),nullptr,nullptr),"set-lpac");
    }
    ~JobAttrs(){if(list)DeleteProcThreadAttributeList(list);}
};
PSID ReadPackage(const wstring& root) {
    Handle h; h.h=CreateFileW((root+L"\\private\\package.sid").c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr);
    Check(h.h!=INVALID_HANDLE_VALUE,"open-package-sid"); char s[192]{}; DWORD size=0;
    Check(ReadFile(h.h,s,sizeof(s)-1,&size,nullptr) && size && size<sizeof(s)-1,"read-package-sid");
    Check(!strncmp(s,"S-1-15-2-",9),"package-sid-format");
    PSID result=nullptr; Check(ConvertStringSidToSidA(s,&result),"parse-package-sid"); return result;
}
DWORD TokenProof(HANDLE process,PSID package,bool lpac) {
    Handle token; Check(OpenProcessToken(process,TOKEN_QUERY,&token.h),"query-child-token");
    auto in=Info(token.h,TokenIsAppContainer);
    if((*reinterpret_cast<DWORD*>(in.data())!=0)!=(package!=nullptr)) return 0x21000001;
    if(!package)return 0;
    auto child=Info(token.h,TokenAppContainerSid),cap=Info(token.h,TokenCapabilities),mode=Info(token.h,TokenIsLessPrivilegedAppContainer);
    if(!EqualSid(reinterpret_cast<TOKEN_APPCONTAINER_INFORMATION*>(child.data())->TokenAppContainer,package)) return 0x21000002;
    if(reinterpret_cast<TOKEN_GROUPS*>(cap.data())->GroupCount!=0) return 0x21000003;
    if((*reinterpret_cast<DWORD*>(mode.data())!=0)!=lpac) return 0x21000004;
    return 0;
}
DWORD Tree(Handle& proc,JobAttrs& attrs,DWORD original) {
    DWORD count=0; ULONG_PTR other=0;
    for(int i=0;i<100;i++) {
        struct {DWORD assigned; DWORD listed; ULONG_PTR pids[4];} list{};
        if(!QueryInformationJobObject(attrs.job.h,JobObjectBasicProcessIdList,&list,sizeof(list),nullptr)) return GetLastError();
        count=list.listed;
        if(count==2) {other=list.pids[list.pids[0]==original?1:0];break;}
        if(WaitForSingleObject(proc.h,50)==WAIT_OBJECT_0) {DWORD code=0;GetExitCodeProcess(proc.h,&code);return code?code:0x21000005;}
    }
    if(!other)return WAIT_TIMEOUT;
    Handle child; child.h=OpenProcess(SYNCHRONIZE|PROCESS_QUERY_LIMITED_INFORMATION,FALSE,static_cast<DWORD>(other));
    if(!child.h)return GetLastError();
    BOOL member=FALSE; if(!IsProcessInJob(child.h,attrs.job.h,&member) || !member)return 0x21000006;
    CloseHandle(attrs.job.h); attrs.job.h=nullptr;
    return WaitForSingleObject(proc.h,5000)==WAIT_OBJECT_0 && WaitForSingleObject(child.h,5000)==WAIT_OBJECT_0?0:WAIT_TIMEOUT;
}
DWORD Probe(HANDLE primary,PSID package,bool lpac,const wstring& op,const wstring& root,const wstring& work,Desktop& desk,std::vector<wchar_t>& env,DWORD& pid) {
    JobAttrs job(package,lpac);
    auto exe=root+(op==L"managed"?L"\\CngManagedProbe.exe":L"\\probe.exe");
    auto cmd=L"\""+exe+L"\""+(op==L"managed"?L"":L" --"+op);
    STARTUPINFOEXW start{}; start.StartupInfo.cb=sizeof(start); start.StartupInfo.lpDesktop=desk.name.data(); start.lpAttributeList=job.list;
    PROCESS_INFORMATION info{};
    if(!CreateProcessAsUserW(primary,exe.c_str(),cmd.data(),nullptr,nullptr,FALSE,
          EXTENDED_STARTUPINFO_PRESENT|CREATE_UNICODE_ENVIRONMENT|CREATE_NO_WINDOW|CREATE_SUSPENDED,env.data(),work.c_str(),&start.StartupInfo,&info)) return GetLastError()|0x22000000u;
    Handle proc,thread; proc.h=info.hProcess; thread.h=info.hThread; pid=info.dwProcessId;
    DWORD proof=TokenProof(proc.h,package,lpac);
    if(proof)return proof;
    if(ResumeThread(thread.h)==static_cast<DWORD>(-1))return GetLastError()|0x23000000u;
    if(op==L"tree")return Tree(proc,job,pid);
    if(WaitForSingleObject(proc.h,25000)!=WAIT_OBJECT_0)return WAIT_TIMEOUT;
    DWORD code=0; Check(GetExitCodeProcess(proc.h,&code),"probe-exit");return code;
}
struct RegisteredProfile {
    HANDLE token; PROFILEINFOW profile{}; wstring name,workspace; bool registered=false;
    explicit RegisteredProfile(HANDLE who):token(who){}
    void Create(const wstring& root,PSID expected) {
        wchar_t account[]=L"PoeCngDiag";
        profile.dwSize=sizeof(profile);profile.dwFlags=PI_NOUI;profile.lpUserName=account;
        Check(LoadUserProfileW(token,&profile),"load-ordinary-profile");
        name=FixtureText(root,false);
        Check(ImpersonateLoggedOnUser(token),"impersonate-profile-registration");
        PSID actual=nullptr;
        HRESULT hr=CreateAppContainerProfile(name.c_str(),name.c_str(),L"Disposable lowbox fixture",nullptr,0,&actual);
        if(SUCCEEDED(hr))registered=true;
        wchar_t* path=nullptr;
        if(SUCCEEDED(hr)&&actual&&EqualSid(actual,expected))hr=GetAppContainerFolderPath(SidText(expected).c_str(),&path);
        else if(SUCCEEDED(hr))hr=E_UNEXPECTED;
        if(actual)FreeSid(actual);
        Check(RevertToSelf(),"restore-after-registration");
        if(FAILED(hr)||!path)throw Failure{"register-package-profile",static_cast<DWORD>(hr)};
        wstring directory=path;CoTaskMemFree(path);
        auto expectedPath=FixtureText(root,true)+L"\\AppData\\Local\\Packages\\"+name;
        Check(!_wcsicmp(directory.c_str(),expectedPath.c_str()),"expected-canonical-package-root");
        // Create as the owning ordinary account, never SYSTEM, and put runtime
        // scratch inside its official package data. No separate work-tree grant.
        Check(ImpersonateLoggedOnUser(token),"impersonate-package-workspace");
        workspace=directory+L"\\LocalState";
        BOOL created=CreateDirectoryW(workspace.c_str(),nullptr);DWORD result=GetLastError();
        Check(RevertToSelf(),"restore-after-workspace");
        if(!created&&result!=ERROR_ALREADY_EXISTS)throw Failure{"create-package-workspace",result};
        // Prepare a real ordinary-user registry canary and check its positive
        // control from that identity. The lowbox then opens this exact HKU key.
        Check(ImpersonateLoggedOnUser(token),"impersonate-registry-fixture");
        HKEY hive=nullptr, key=nullptr;DWORD disposition=0;
        LONG err=RegOpenCurrentUser(KEY_CREATE_SUB_KEY,&hive);
        if(!err)err=RegCreateKeyExW(hive,(L"Software\\"+name).c_str(),0,nullptr,0,KEY_SET_VALUE,nullptr,&key,&disposition);
        if(key)RegCloseKey(key);
        if(hive)RegCloseKey(hive);
        Check(RevertToSelf(),"restore-after-registry-fixture");
        if(err)throw Failure{"create-ordinary-registry-canary",static_cast<DWORD>(err)};
    }
    ~RegisteredProfile() {
        if(registered&&ImpersonateLoggedOnUser(token)) {DeleteAppContainerProfile(name.c_str());RevertToSelf();}
        if(profile.hProfile)UnloadUserProfile(token,profile.hProfile);
    }
};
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
        Local package; package.p=ReadPackage(root);
        Desktop desktop; desktop.Make(logonName,SidText(package.p));
        RegisteredProfile registered(primary.h);registered.Create(root,package.p);
        work=registered.workspace;
        auto minimal=Env(work);
        for(const char* mode:{"ordinary","appcontainer","lpac"}) {
            bool normal=strcmp(mode,"ordinary")==0, lpac=strcmp(mode,"lpac")==0;
            for(auto op:operations) {
                if(normal && wcscmp(op,L"workerfile") && wcscmp(op,L"broad-low") && wcscmp(op,L"packages-low") && wcscmp(op,L"common-temp") && wcscmp(op,L"user-registry")) continue;
                if(!wcscmp(op,L"workspace")) DeleteFileW((work+L"\\verified.dat").c_str());
                DWORD pid=0,code=0;
                try { code=Probe(primary.h,normal?nullptr:package.p,lpac,op,root,work,desktop,minimal,pid); }
                catch(const Failure& e) {fprintf(report.get(),"probe-failure stage=%s code=%lu\n",e.stage,e.error);code=e.error|0x24000000u;}
                if(!wcscmp(op,L"workspace") && code==0) {
                    Handle f; f.h=CreateFileW((work+L"\\verified.dat").c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr);
                    char value[8]{};DWORD n=0;
                    if(f.h==INVALID_HANDLE_VALUE || !ReadFile(f.h,value,8,&n,nullptr) || n!=8 || memcmp(value,"verified",8))code=0x21000007;
                }
                fprintf(report.get(),"row token=%s op=%ls pid=%lu code=%lu\n",mode,op,pid,code);fflush(report.get());
            }
        }
        return 0;
    } catch (const Failure& e) {
        fprintf(report.get(),"failure stage=%s code=%lu\n",e.stage,e.error); return 1;
    }
}
}
int wmain(int argc,wchar_t** argv) {
    if(argc==2 && wcsncmp(argv[1],L"--",2)==0 && wcscmp(argv[1],L"--matrix")) {try {return Child(argv[1]);} catch (...) {return 0x25000000;} }
    if(argc==2 && !wcscmp(argv[1],L"--matrix")) { try { return Matrix(); } catch (...) {return 2;} }
    return 3;
}
