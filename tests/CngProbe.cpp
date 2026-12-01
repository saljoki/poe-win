// Disposable, fixed-operation diagnostic. The child can only load the OS's bcrypt.dll.
// The broker creates children from its own protected binary with a fixed command line.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wincrypt.h>
#include <userenv.h>
#include <objbase.h>
#include <sddl.h>
#include <aclapi.h>
#include <stdio.h>
#include <string>
#include <vector>
#include <memory>
#include <algorithm>
#include <map>
#include <thread>
#include <cwctype>
#include <evntrace.h>
#include <evntcons.h>
#include <tdh.h>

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
#include "CngTrace.h"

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
constexpr const wchar_t* operations[]={L"cng",L"workspace",L"workerfile",L"credential",L"ledger",L"common-temp",L"broad-low",L"packages-low",L"managed",L"tree",L"outside-profile",L"folder-query",L"detached-work",L"package-localstate",L"package-ac",L"package-temp",L"user-registry",L"package-registry",L"credential-write",L"read-image",L"child-policy",L"tree-explicit",L"tree-default",L"broker-tree"};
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
wstring WorkspaceLocator(const wstring& root) {
    Handle h;h.h=CreateFileW((root+L"\\packagepath.txt").c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr);
    Check(h.h!=INVALID_HANDLE_VALUE,"open-workspace-locator");wchar_t buf[1024]{};DWORD n=0;
    Check(ReadFile(h.h,buf,sizeof(buf)-sizeof(wchar_t),&n,nullptr)&&n>0&&!(n%sizeof(wchar_t)),"read-workspace-locator");
    return buf;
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
wstring FixtureDesktop(const wstring& root) {
    Handle f;f.h=CreateFileW((root+L"\\desktop.txt").c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr);
    Check(f.h!=INVALID_HANDLE_VALUE,"open-desktop-locator");wchar_t name[80]{};DWORD n=0;
    Check(ReadFile(f.h,name,sizeof(name)-sizeof(wchar_t),&n,nullptr)&&n>0&&!(n%sizeof(wchar_t)),"read-desktop-locator");
    wstring result=name, prefix=L"PoeCngDiag-",suffix=L"\\Default";
    Check(result.size()>prefix.size()+suffix.size()&&result.rfind(prefix,0)==0&&result.substr(result.size()-suffix.size())==suffix&&
       result.substr(prefix.size(),result.size()-prefix.size()-suffix.size()).find_first_not_of(L"0123456789")==wstring::npos,"validate-desktop-locator");
    return result;
}
#include "CngRegistry.h"

int Child(const wstring& op,HANDLE clock=nullptr) {
    if(op.rfind(L"--reg-",0)==0)return PrivateRegistry::Operation(op.substr(6));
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
        auto relative=op==L"--package-ac"?L"\\AC":op==L"--package-temp"?L"\\TempState":L"\\LocalState";
        auto state=WorkspaceLocator(root)+relative;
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
    if(op==L"--read-image")return FileAccess(self,GENERIC_READ|GENERIC_EXECUTE,OPEN_EXISTING);
    if(op==L"--child-policy"){
        PROCESS_MITIGATION_CHILD_PROCESS_POLICY policy{};
        if(!GetProcessMitigationPolicy(GetCurrentProcess(),ProcessChildProcessPolicy,&policy,sizeof(policy)))return 0x31000000u|GetLastError();
        return policy.Flags;
    }
    if(op==L"--sleep") {Sleep(90000); return 0;}
    if(op==L"--tree"||op==L"--tree-explicit"||op==L"--tree-default"||op==L"--tree-trace") {
        STARTUPINFOW start{sizeof(start)}; PROCESS_INFORMATION pi{};
        auto cmd=L"\""+self+L"\" --sleep";
        wstring desktop;
        if(op==L"--tree-explicit"){desktop=FixtureDesktop(root);start.lpDesktop=desktop.data();start.dwFlags=STARTF_USESHOWWINDOW;start.wShowWindow=SW_HIDE;}
        DWORD flags=op==L"--tree-default"?0:CREATE_NO_WINDOW;
        LARGE_INTEGER bounds[2]{};
        if(clock) {Check(SetHandleInformation(clock,HANDLE_FLAG_INHERIT,0),"private-clock-writer");QueryPerformanceCounter(&bounds[0]);}
        BOOL created=CreateProcessW(self.c_str(),cmd.data(),nullptr,nullptr,FALSE,flags,nullptr,nullptr,&start,&pi);
        DWORD creationErr=GetLastError();
        if(clock){QueryPerformanceCounter(&bounds[1]);DWORD n=0;Check(WriteFile(clock,bounds,sizeof(bounds),&n,nullptr)&&n==sizeof(bounds),"publish-clock-bounds");CloseHandle(clock);}
        if(!created)return 0x2a000000u|creationErr;
        Handle thread,child;thread.h=pi.hThread;child.h=pi.hProcess;
        if(WaitForSingleObject(child.h,1200)==WAIT_OBJECT_0){DWORD code=0;GetExitCodeProcess(child.h,&code);return code?code:0x29000000;}
        Sleep(90000);return 0;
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
        static unsigned sequence=0;name=L"PoeCngDiag-"+std::to_wstring(GetCurrentProcessId())+std::to_wstring(++sequence);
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
struct UserEnvironment {
    void* block{};~UserEnvironment(){if(block)DestroyEnvironmentBlock(block);}
    void Make(HANDLE token){Check(CreateEnvironmentBlock(&block,token,FALSE),"create-os-user-environment");}
};
std::vector<wchar_t> StandardEnvironment(const wstring& root,const wstring& temp) {
    auto original=FixtureText(root,true),windows=KnownDir(GetWindowsDirectoryW),system=KnownDir(GetSystemDirectoryW);
    auto drive=windows.substr(0,2);auto pos=root.find_last_of(L'\\');auto programs=root.substr(0,pos);
    wchar_t computer[256]{};DWORD n=256;Check(GetComputerNameW(computer,&n),"known-computer-name");
    if(original.size()<4||original[1]!=L':'||programs.size()<4||windows.size()<4)throw Failure{"trusted-environment-path",ERROR_INVALID_DATA};
    // All paths come from the protected fixture, owning profile or machine.
    // No user/machine-defined runtime hooks, networking settings or tokens.
    std::vector<wstring> vars{
      L"ALLUSERSPROFILE="+drive+L"\\ProgramData",L"APPDATA="+original+L"\\AppData\\Roaming",
      L"CommonProgramFiles="+programs+L"\\Common Files",L"CommonProgramFiles(x86)="+drive+L"\\Program Files (x86)\\Common Files",
      L"CommonProgramW6432="+programs+L"\\Common Files",L"COMPUTERNAME="+wstring(computer),L"ComSpec="+system+L"\\cmd.exe",
      L"DOTNET_BUNDLE_EXTRACT_BASE_DIR="+temp,L"HOMEDRIVE="+original.substr(0,2),L"HOMEPATH="+original.substr(2),
      L"LOCALAPPDATA="+original+L"\\AppData\\Local",L"OS=Windows_NT",L"PATH="+system,L"ProgramData="+drive+L"\\ProgramData",
      L"ProgramFiles="+programs,L"ProgramFiles(x86)="+drive+L"\\Program Files (x86)",L"ProgramW6432="+programs,
      L"PUBLIC="+original.substr(0,original.find_last_of(L'\\'))+L"\\Public",
      L"SystemDrive="+drive,L"SystemRoot="+windows,L"TEMP="+temp,L"TMP="+temp,L"USERDOMAIN="+wstring(computer),
      L"USERNAME=PoeCngDiag",L"USERPROFILE="+original,L"WINDIR="+windows};
    std::sort(vars.begin(),vars.end(),[](const auto& a,const auto& b){return _wcsicmp(a.c_str(),b.c_str())<0;});
    std::vector<wchar_t> out;for(const auto& var:vars){out.insert(out.end(),var.begin(),var.end());out.push_back(0);}
    out.push_back(0);return out;
}
struct RegistryReadCapability {
    PSID* groups=nullptr;PSID* capabilities=nullptr;DWORD groupCount=0,count=0;
    PSID Derive() {
        using DeriveFn=BOOL(WINAPI*)(LPCWSTR,PSID**,DWORD*,PSID**,DWORD*);
        auto fn=reinterpret_cast<DeriveFn>(GetProcAddress(GetModuleHandleW(L"KernelBase.dll"),"DeriveCapabilitySidsFromName"));
        Check(fn!=nullptr,"find-capability-derivation");
        Check(fn(L"registryRead",&groups,&groupCount,&capabilities,&count),"derive-registry-read");
        if(count!=1||!IsValidSid(capabilities[0])||SidText(capabilities[0]).rfind(L"S-1-15-3-",0)!=0)
            throw Failure{"unexpected-read-capability-sid",ERROR_INVALID_DATA};
        return capabilities[0];
    }
    ~RegistryReadCapability() {
        if(groups){for(DWORD i=0;i<groupCount;i++)LocalFree(groups[i]);LocalFree(groups);}
        if(capabilities){for(DWORD i=0;i<count;i++)LocalFree(capabilities[i]);LocalFree(capabilities);}
    }
};
struct JobAttrs {
    Handle job; SECURITY_CAPABILITIES caps{}; DWORD optOut=1; // PROCESS_CREATION_ALL_APPLICATION_PACKAGES_OPT_OUT
    Bytes buf; LPPROC_THREAD_ATTRIBUTE_LIST list{};SID_AND_ATTRIBUTES granted{};
    JobAttrs(PSID package,bool lpac,HANDLE* inherit=nullptr,PSID singleCap=nullptr) {
        job.h=CreateJobObjectW(nullptr,nullptr); Check(job.h!=nullptr,"create-job");
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{}; limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        Check(SetInformationJobObject(job.h,JobObjectExtendedLimitInformation,&limits,sizeof(limits)),"set-job-limits");
        DWORD count=(package?(lpac?3:2):1)+(inherit?1:0);
        SIZE_T len=0; InitializeProcThreadAttributeList(nullptr,count,0,&len);
        buf.resize(len); list=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(buf.data());
        Check(InitializeProcThreadAttributeList(list,count,0,&len),"init-attributes");
        Check(UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_JOB_LIST,&job.h,sizeof(job.h),nullptr,nullptr),"attach-job");
        if(inherit)Check(UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,inherit,sizeof(HANDLE),nullptr,nullptr),"inherit-only-clock-writer");
        if(package) {
            caps.AppContainerSid=package;
            if(singleCap){granted.Sid=singleCap;granted.Attributes=SE_GROUP_ENABLED;caps.Capabilities=&granted;caps.CapabilityCount=1;}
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
bool TokenCanRead(HANDLE imp,const wstring& allowed) {
    Local descriptor;Security(L"O:SYG:SYD:P(A;;0x1;;;WD)(A;;0x1;;;"+allowed+L")",descriptor);
    GENERIC_MAPPING mapping{1,2,4,7};DWORD granted=0;BOOL accept=FALSE;
    alignas(PRIVILEGE_SET) BYTE priv[1024]{};DWORD size=sizeof(priv);
    Check(AccessCheck(descriptor.p,imp,1,&mapping,reinterpret_cast<PRIVILEGE_SET*>(priv),&size,&granted,&accept),"suspended-token-access-check");
    return accept && (granted&1);
}
DWORD TokenProof(HANDLE process,PSID package,bool lpac,DWORD& attestation,HANDLE originalToken,PSID singleCap=nullptr) {
    Handle token; Check(OpenProcessToken(process,TOKEN_QUERY|TOKEN_DUPLICATE,&token.h),"query-child-token");
    auto in=Info(token.h,TokenIsAppContainer);
    if((*reinterpret_cast<DWORD*>(in.data())!=0)!=(package!=nullptr)) return 0x21000001;
    if(!package)return 0;
    Handle caller; Check(OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&caller.h),"query-ordinary-broker");
    auto original=Info(originalToken?originalToken:caller.h,TokenUser),issued=Info(token.h,TokenUser);
    if(!EqualSid(reinterpret_cast<TOKEN_USER*>(original.data())->User.Sid,reinterpret_cast<TOKEN_USER*>(issued.data())->User.Sid))return 0x21000008;
    auto child=Info(token.h,TokenAppContainerSid),cap=Info(token.h,TokenCapabilities);
    if(!EqualSid(reinterpret_cast<TOKEN_APPCONTAINER_INFORMATION*>(child.data())->TokenAppContainer,package)) return 0x21000002;
    auto rights=reinterpret_cast<TOKEN_GROUPS*>(cap.data());
    if(rights->GroupCount!=(singleCap?1u:0u))return 0x21000003;
    if(singleCap&&(!EqualSid(rights->Groups[0].Sid,singleCap)||!(rights->Groups[0].Attributes&SE_GROUP_ENABLED)||
       (rights->Groups[0].Attributes&SE_GROUP_USE_FOR_DENY_ONLY)))return 0x21000003;
    Handle imp;Check(DuplicateToken(token.h,SecurityImpersonation,&imp.h),"duplicate-suspended-token");
    if(!TokenCanRead(imp.h,SidText(package))||TokenCanRead(imp.h,L"S-1-15-2-1")==lpac)return 0x21000009;
    DWORD low=0,returned=0;
    if(GetTokenInformation(token.h,TokenIsLessPrivilegedAppContainer,&low,sizeof(low),&returned)){
        if(returned!=sizeof(low)||(low!=0)!=lpac)return 0x21000004;
        attestation=1;
    }else{
        DWORD err=GetLastError();
        if(err!=ERROR_INVALID_PARAMETER)return err|0x24000000u;
        // Diagnostic only. Windows can omit this token info class. Require the
        // independent AAP file access difference between the two real tokens.
        attestation=3;
    }
    return 0;
}
DWORD Tree(Handle& proc,JobAttrs& attrs,DWORD original,PSID package,bool lpac,HANDLE backing,PSID singleCap) {
    DWORD maxSeen=0;Handle child;auto self=PathOfSelf();
    for(int i=0;i<100&&!child.h;i++){
        struct {DWORD assigned;DWORD listed;ULONG_PTR pids[32];} members{};
        if(!QueryInformationJobObject(attrs.job.h,JobObjectBasicProcessIdList,&members,sizeof(members),nullptr))return 0x2b000000u|GetLastError();
        maxSeen=(maxSeen>members.listed?maxSeen:members.listed);
        for(DWORD j=0;j<members.listed;j++){
            DWORD id=static_cast<DWORD>(members.pids[j]);if(id==original)continue;
            Handle candidate;candidate.h=OpenProcess(SYNCHRONIZE|PROCESS_QUERY_LIMITED_INFORMATION,FALSE,id);
            if(!candidate.h)continue;
            wchar_t path[1024]{};DWORD n=1024;
            if(QueryFullProcessImageNameW(candidate.h,0,path,&n)&&!_wcsicmp(self.c_str(),path)){child.h=candidate.h;candidate.h=nullptr;break;}
        }
        if(!child.h&&WaitForSingleObject(proc.h,50)==WAIT_OBJECT_0){DWORD code=0;GetExitCodeProcess(proc.h,&code);return code?code:0x21000005;}
    }
    if(!child.h)return 0x2c000000u|maxSeen;
    BOOL member=FALSE; if(!IsProcessInJob(child.h,attrs.job.h,&member) || !member)return 0x21000006;
    DWORD childAttest=0;
    if(package){DWORD proof=TokenProof(child.h,package,lpac,childAttest,backing,singleCap);if(proof)return proof;}
    Check(CloseHandle(attrs.job.h),"close-tree-job");attrs.job.h=nullptr;
    DWORD parent=WaitForSingleObject(proc.h,5000),desc=WaitForSingleObject(child.h,5000);
    return parent==WAIT_OBJECT_0 && desc==WAIT_OBJECT_0?0:0x2e000000u|(parent!=WAIT_OBJECT_0?1u:0u)|(desc!=WAIT_OBJECT_0?2u:0u);
}
DWORD Probe(HANDLE primary,PSID package,bool lpac,const wstring& op,const wstring& root,const wstring& work,const wchar_t* desktop,void* env,DWORD& pid,DWORD& attestation,bool impersonate=false,NestedTrace::Session* trace=nullptr,bool detached=false,PSID singleCap=nullptr,PrivateRegistry::Guard* guard=nullptr,int phase=0) {
    if(trace)trace->PrepareClock();
    JobAttrs job(package,lpac,trace?&trace->clockWrite.h:nullptr,singleCap);
    auto exe=root+(op==L"managed"?L"\\CngManagedProbe.exe":L"\\probe.exe");
    auto cmd=L"\""+exe+L"\""+(op==L"managed"?L"":L" --"+(op==L"broker-tree"?L"sleep":op));
    if(trace)cmd+=L" "+std::to_wstring(reinterpret_cast<ULONG_PTR>(trace->clockWrite.h));
    STARTUPINFOEXW start{}; start.StartupInfo.cb=sizeof(start); start.StartupInfo.lpDesktop=const_cast<wchar_t*>(desktop); start.lpAttributeList=job.list;
    PROCESS_INFORMATION info{};
    DWORD flags=EXTENDED_STARTUPINFO_PRESENT|CREATE_UNICODE_ENVIRONMENT|(detached?DETACHED_PROCESS:CREATE_NO_WINDOW)|CREATE_SUSPENDED;
    if(impersonate)Check(ImpersonateLoggedOnUser(primary),"impersonate-worker-create");
    BOOL created=primary?CreateProcessAsUserW(primary,exe.c_str(),cmd.data(),nullptr,nullptr,trace!=nullptr,flags,env,work.c_str(),&start.StartupInfo,&info):
        CreateProcessW(exe.c_str(),cmd.data(),nullptr,nullptr,FALSE,flags,env,work.c_str(),&start.StartupInfo,&info);
    DWORD creationError=GetLastError();
    if(impersonate)Check(RevertToSelf(),"restore-after-create");
    if(!created)return creationError|0x22000000u;
    Handle proc,thread; proc.h=info.hProcess; thread.h=info.hThread; pid=info.dwProcessId;
    DWORD proof=TokenProof(proc.h,package,lpac,attestation,primary,singleCap);
    if(proof)return proof;
    if(guard){
        auto user=Info(primary,TokenUser);
        if(phase==2)guard->Before(proc.h);
        else if(phase==1)guard->RestoreFresh(proc.h);
        else guard->Apply(proc.h,reinterpret_cast<TOKEN_USER*>(user.data())->User.Sid,package);
    }
    if(trace)trace->Start(pid);
    if(ResumeThread(thread.h)==static_cast<DWORD>(-1))return GetLastError()|0x23000000u;
    if(op==L"broker-tree"){
        auto fixed=L"\""+exe+L"\" --sleep";
        if(impersonate)Check(ImpersonateLoggedOnUser(primary),"impersonate-second-worker");
        PROCESS_INFORMATION second{};
        BOOL ok=CreateProcessAsUserW(primary,exe.c_str(),fixed.data(),nullptr,nullptr,FALSE,flags,env,work.c_str(),&start.StartupInfo,&second);
        DWORD error=GetLastError();
        if(impersonate)Check(RevertToSelf(),"restore-second-worker");
        if(!ok)return 0x32000000u|error;
        Handle secondProc,secondThread;secondProc.h=second.hProcess;secondThread.h=second.hThread;
        DWORD otherAttest=0,proof2=TokenProof(secondProc.h,package,lpac,otherAttest,primary,singleCap);
        if(proof2||otherAttest!=attestation)return proof2?proof2:0x2100000a;
        if(ResumeThread(secondThread.h)!=1)return 0x33000000u|GetLastError();
        return Tree(proc,job,pid,package,lpac,primary,singleCap);
    }
    if(op==L"tree"||op==L"tree-explicit"||op==L"tree-default"||op==L"tree-trace")return Tree(proc,job,pid,package,lpac,primary,singleCap);
    if(WaitForSingleObject(proc.h,25000)!=WAIT_OBJECT_0)return WAIT_TIMEOUT;
    DWORD code=0; Check(GetExitCodeProcess(proc.h,&code),"probe-exit");return code;
}
struct RelayResult { DWORD pid,attestation,result; };
struct View{RelayResult* p{};~View(){if(p)UnmapViewOfFile(p);}};
int Relay(const wstring& mode,const wstring& op,const wstring& numeric) {
    if(!(mode==L"appcontainer"||mode==L"lpac"||mode==L"reference"||mode==L"reference-minimal"||mode==L"safe-minimal")||!std::any_of(std::begin(operations),std::end(operations),[&](auto name){return op==name;})||
       numeric.empty()||numeric.size()>20||numeric.find_first_not_of(L"0123456789")!=wstring::npos)return ERROR_INVALID_PARAMETER;
    HANDLE shared=reinterpret_cast<HANDLE>(_wcstoui64(numeric.c_str(),nullptr,10));
    Check(SetHandleInformation(shared,HANDLE_FLAG_INHERIT,0),"disable-relay-map-inheritance");
    View view;view.p=static_cast<RelayResult*>(MapViewOfFile(shared,FILE_MAP_WRITE,0,0,sizeof(RelayResult)));
    Check(view.p!=nullptr,"map-relay-result");
    auto self=PathOfSelf(),root=self.substr(0,self.rfind(L'\\'));wchar_t cwd[1024]{};
    DWORD n=GetCurrentDirectoryW(1024,cwd);Check(n>0&&n<1024&&!_wcsicmp(cwd,root.c_str()),"protected-relay-workspace");
    auto work=WorkspaceLocator(root)+L"\\AC";
    PSID sid=nullptr;HRESULT hr=DeriveAppContainerSidFromAppContainerName(FixtureText(root,false).c_str(),&sid);
    if(FAILED(hr))return hr;
    auto env=(mode==L"reference-minimal"||mode==L"safe-minimal")?Env(work):StandardEnvironment(root,work);
    UserEnvironment reference;
    if(mode==L"reference") {Handle owner;Check(OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY|TOKEN_DUPLICATE,&owner.h),"reference-owner-token");reference.Make(owner.h);}
    try {view.p->result=Probe(nullptr,sid,mode!=L"appcontainer",op,root,work,nullptr,reference.block?reference.block:env.data(),view.p->pid,view.p->attestation);}
    catch(const Failure& e){view.p->result=e.error|0x24000000u;}
    FreeSid(sid);return 0;
}
DWORD RunAsWorker(HANDLE token,const wstring& mode,const wstring& op,const wstring& root,const wstring& work,Desktop& desk,void* env,DWORD& pid,DWORD& attestation) {
    // The SYSTEM parent chooses the protected executable and operation. The
    // ordinary broker receives one small, anonymous result mapping. Its own
    // fixed child has handle inheritance disabled.
    SECURITY_ATTRIBUTES sa{sizeof(sa),nullptr,TRUE};Handle shared;
    shared.h=CreateFileMappingW(INVALID_HANDLE_VALUE,&sa,PAGE_READWRITE,0,sizeof(RelayResult),nullptr);
    Check(shared.h!=nullptr,"create-relay-map");View view;
    view.p=static_cast<RelayResult*>(MapViewOfFile(shared.h,FILE_MAP_READ|FILE_MAP_WRITE,0,0,sizeof(RelayResult)));
    Check(view.p!=nullptr,"read-relay-result");view.p->result=0x28000001;
    Handle job;job.h=CreateJobObjectW(nullptr,nullptr);Check(job.h!=nullptr,"create-relay-job");
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    Check(SetInformationJobObject(job.h,JobObjectExtendedLimitInformation,&limits,sizeof(limits)),"bound-relay-tree");
    SIZE_T size=0;InitializeProcThreadAttributeList(nullptr,2,0,&size);Bytes buffer(size);
    auto list=reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(buffer.data());
    Check(InitializeProcThreadAttributeList(list,2,0,&size),"init-relay-attrs");
    bool ok=UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_JOB_LIST,&job.h,sizeof(job.h),nullptr,nullptr)&&
        UpdateProcThreadAttribute(list,0,PROC_THREAD_ATTRIBUTE_HANDLE_LIST,&shared.h,sizeof(shared.h),nullptr,nullptr);
    auto exe=root+L"\\probe.exe",cmd=L"\""+exe+L"\" --relay "+mode+L" "+op+L" "+std::to_wstring(reinterpret_cast<ULONG_PTR>(shared.h));
    STARTUPINFOEXW start{};start.StartupInfo.cb=sizeof(start);start.StartupInfo.lpDesktop=desk.name.data();start.lpAttributeList=list;PROCESS_INFORMATION info{};
    if(ok)ok=CreateProcessAsUserW(token,exe.c_str(),cmd.data(),nullptr,nullptr,TRUE,EXTENDED_STARTUPINFO_PRESENT|CREATE_NO_WINDOW|CREATE_UNICODE_ENVIRONMENT,
        env,root.c_str(),&start.StartupInfo,&info)!=FALSE;
    DWORD error=GetLastError();DeleteProcThreadAttributeList(list);
    if(!ok)throw Failure{"start-ordinary-relay",error};
    Handle proc,thread;proc.h=info.hProcess;thread.h=info.hThread;
    if(WaitForSingleObject(proc.h,35000)!=WAIT_OBJECT_0)return WAIT_TIMEOUT;
    DWORD code=0;Check(GetExitCodeProcess(proc.h,&code),"ordinary-relay-result");
    pid=view.p->pid;attestation=view.p->attestation;return code?code:view.p->result;
}
wstring DirectoryName(const wstring& path) {
    Handle h;h.h=CreateFileW(path.c_str(),FILE_READ_ATTRIBUTES,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,nullptr,OPEN_EXISTING,FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_OPEN_REPARSE_POINT,nullptr);
    Check(h.h!=INVALID_HANDLE_VALUE,"open-owned-directory");
    BY_HANDLE_FILE_INFORMATION info{};Check(GetFileInformationByHandle(h.h,&info),"inspect-owned-directory");
    if(!(info.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)||(info.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT))throw Failure{"reparse-in-owned-path",ERROR_INVALID_DATA};
    wchar_t buf[1024]{};DWORD n=GetFinalPathNameByHandleW(h.h,buf,1024,FILE_NAME_NORMALIZED|VOLUME_NAME_DOS);
    Check(n>0 && n<1024,"canonical-directory");
    wstring value=buf; if(value.rfind(L"\\\\?\\",0)==0)value.erase(0,4);
    return value;
}
bool Same(const wstring& a,const wstring& b){return !_wcsicmp(a.c_str(),b.c_str());}
bool Under(const wstring& value,const wstring& parent){return value.size()>parent.size()+1 && value[parent.size()]==L'\\' && !_wcsnicmp(value.c_str(),parent.c_str(),parent.size());}
bool GrantedPackage(wstring dir,PSID package) {
    PACL acl=nullptr;Local descriptor;
    DWORD err=GetNamedSecurityInfoW(dir.data(),SE_FILE_OBJECT,DACL_SECURITY_INFORMATION,nullptr,nullptr,&acl,nullptr,&descriptor.p);
    if(err)throw Failure{"read-package-directory-acl",err};
    if(!acl)return false;
    for(DWORD i=0;i<acl->AceCount;i++){
        void* raw=nullptr;Check(GetAce(acl,i,&raw),"read-package-ace");
        auto ace=static_cast<ACCESS_ALLOWED_ACE*>(raw);
        if(ace->Header.AceType==ACCESS_ALLOWED_ACE_TYPE && EqualSid(&ace->SidStart,package))return true;
    }
    return false;
}
wstring RegisteredRoot(HANDLE token,const wstring& locator,const wstring& api,const wstring& name,PSID sid,FILE* report,wstring& workspace) {
    wchar_t profile[1024]{};DWORD n=1024;
    Check(GetUserProfileDirectoryW(token,profile,&n),"user-token-profile");
    wstring owner=DirectoryName(profile);
    if(!Same(owner,DirectoryName(locator)))throw Failure{"different-user-profile",ERROR_INVALID_DATA};
    // Check each existing component; never adopt a reparse to a different user.
    auto app=DirectoryName(owner+L"\\AppData"),local=DirectoryName(app+L"\\Local"),packages=DirectoryName(local+L"\\Packages");
    wstring reported=api;
    if(reported.rfind(L"\\\\?\\",0)==0)reported.erase(0,4);
    if(!reported.empty()&&reported.back()==L'\\')reported.pop_back();
    wstring kind=L"outside",candidate=packages+L"\\"+name;
    if(Same(reported,local))kind=L"ordinary-local";
    else if(Same(reported,packages))kind=L"packages-parent";
    else if(Under(reported,packages)) {
        wstring rel=reported.substr(packages.size()+1), leaf=rel.substr(0,rel.find(L'\\'));
        auto tail=rel.substr(leaf.size());
        if(leaf.empty()||leaf==L"."||leaf==L".."||leaf.find_first_of(L"/:")!=wstring::npos||Same(leaf,L"Poe.UnrelatedFixture"))throw Failure{"unsafe-package-child",ERROR_INVALID_DATA};
        if(tail.empty()||Same(tail,L"\\AC")||Same(tail,L"\\LocalState")||Same(tail,L"\\AC\\Local")) {
            kind=tail.empty()?L"package-root":Same(tail,L"\\AC")?L"package-ac":Same(tail,L"\\LocalState")?L"package-localstate":L"package-ac-local";
            candidate=packages+L"\\"+leaf;
        }else kind=L"package-other";
    }else if(Under(reported,owner))kind=L"other-worker";
    fprintf(report,"path-class kind=%ls\n",kind.c_str());fflush(report);
    if(GetFileAttributesW(candidate.c_str())==INVALID_FILE_ATTRIBUTES) {
        DWORD err=GetLastError();
        if(err!=ERROR_FILE_NOT_FOUND && err!=ERROR_PATH_NOT_FOUND)throw Failure{"inspect-registered-leaf",err};
        // A new package can have an opaque leaf. Match its explicit package
        // SID on exactly one plain direct child of this authenticated profile.
        WIN32_FIND_DATAW item{};HANDLE list=FindFirstFileW((packages+L"\\*").c_str(),&item);
        Check(list!=INVALID_HANDLE_VALUE,"enumerate-fresh-package");
        wstring found;unsigned entries=0,matches=0;
        do {
            if(++entries>128)break;
            wstring leaf=item.cFileName;
            if(!(item.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)||(item.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT)||leaf==L"."||leaf==L"..")continue;
            auto path=packages+L"\\"+leaf;
            if(GrantedPackage(path,sid)){matches++;found=path;}
        }while(FindNextFileW(list,&item));
        DWORD last=GetLastError();FindClose(list);
        if(entries>128||matches!=1||last!=ERROR_NO_MORE_FILES)throw Failure{"find-unique-package-acl",ERROR_INVALID_DATA};
        candidate=found;
    }
    candidate=DirectoryName(candidate);
    if(!Under(candidate,packages)||candidate.substr(packages.size()+1).find(L'\\')!=wstring::npos)
        throw Failure{"unverified-package-directory",ERROR_ACCESS_DENIED};
    // The OS returns its AC directory, whose ACL differs from its parent.
    // Accept that child only after authenticating the parent, the fresh SID
    // and the API result from CreateAppContainerProfile/GetAppContainerFolderPath.
    bool useApi=kind==L"package-ac"||kind==L"package-ac-local"||kind==L"package-localstate"||kind==L"package-root";
    workspace=useApi?DirectoryName(reported):candidate;
    if(!(Same(workspace,candidate)||Under(workspace,candidate)))throw Failure{"unexpected-package-storage",ERROR_INVALID_DATA};
    if(!GrantedPackage(workspace,sid)) {
        fprintf(report,"workspace-acl kind=no-explicit-package-ace\n");
        // A successful registration returned this fresh SID and Windows itself
        // returned the exact existing directory. An inferred path must also
        // have an explicit SID grant. An authoritative path still must pass
        // a real suspended-token verification and a verified write.
        if(!useApi)throw Failure{"unverified-package-acl",ERROR_ACCESS_DENIED};
    }else fprintf(report,"workspace-acl kind=explicit-package-ace\n");
    return candidate;
}
struct RegisteredProfile {
    HANDLE token; PROFILEINFOW profile{}; wstring name,workspace; bool registered=false;
    explicit RegisteredProfile(HANDLE who):token(who){}
    void Create(const wstring& root,PSID expected,FILE* report,const wstring& alternate=L"") {
        wchar_t account[]=L"PoeCngDiag";
        profile.dwSize=sizeof(profile);profile.dwFlags=PI_NOUI;profile.lpUserName=account;
        Check(LoadUserProfileW(token,&profile),"load-ordinary-profile");
        name=alternate.empty()?FixtureText(root,false):alternate;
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
        directory=RegisteredRoot(token,FixtureText(root,true),directory,name,expected,report,workspace);
        if(alternate.empty()){Handle file;file.h=CreateFileW((root+L"\\packagepath.txt").c_str(),GENERIC_WRITE,FILE_SHARE_READ,nullptr,CREATE_NEW,0,nullptr);
        Check(file.h!=INVALID_HANDLE_VALUE,"publish-workspace-locator");DWORD size=0,length=static_cast<DWORD>(directory.size()*sizeof(wchar_t));
        Check(WriteFile(file.h,directory.data(),length,&size,nullptr)&&size==length,"write-workspace-locator");}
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
    void Remove(){
        Check(ImpersonateLoggedOnUser(token),"impersonate-registry-profile-cleanup");
        HRESULT hr=DeleteAppContainerProfile(name.c_str());Check(RevertToSelf(),"restore-after-profile-cleanup");
        if(FAILED(hr))throw Failure{"remove-registered-private-profile",static_cast<DWORD>(hr)};
        registered=false;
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
        { Handle f;f.h=CreateFileW((root+L"\\desktop.txt").c_str(),GENERIC_WRITE,FILE_SHARE_READ,nullptr,CREATE_NEW,0,nullptr);
          Check(f.h!=INVALID_HANDLE_VALUE,"create-desktop-locator");DWORD n=0,size=static_cast<DWORD>(desktop.name.size()*sizeof(wchar_t));
          Check(WriteFile(f.h,desktop.name.data(),size,&n,nullptr)&&n==size,"write-desktop-locator"); }
        RegisteredProfile registered(primary.h);registered.Create(root,package.p,report.get());
        work=registered.workspace;
        auto minimal=Env(work),safeCaller=StandardEnvironment(root,root),safeChild=StandardEnvironment(root,work);
        UserEnvironment reference;reference.Make(primary.h);
        DWORD controlPid=0,controlAttest=0;
        DWORD controlCode=Probe(primary.h,nullptr,false,L"tree",root,work,desktop.name.c_str(),safeChild.data(),controlPid,controlAttest);
        fprintf(report.get(),"ordinary-nested pid=%lu code=%lu\n",controlPid,controlCode);fflush(report.get());
        RegistryReadCapability registry;
        PSID cap=registry.Derive();
        PrivateRegistry::Guard guard;guard.report=report.get();
        auto test=[&](const char* label,const wchar_t* operation,HANDLE owner,Desktop& station,DWORD wanted,PrivateRegistry::Guard* policy=nullptr,int phase=0){
            DWORD pid=0,attest=0;
            DWORD result=Probe(owner,package.p,true,operation,root,work,station.name.c_str(),safeChild.data(),pid,attest,true,nullptr,false,cap,policy,phase);
            fprintf(report.get(),"private-reg op=%s pid=%lu attest=%lu code=%lu\n",label,pid,attest,result);fflush(report.get());
            if(wanted!=result||!pid||!attest)throw Failure{"private-registry-assertion",result};
        };
        test("pristine-census",L"cng",primary.h,desktop,0,&guard,2);
        test("seed",L"reg-seed",primary.h,desktop,0);
        Handle other;ReadCredential(root,other);
        auto stats1=Info(primary.h,TokenStatistics),stats2=Info(other.h,TokenStatistics);
        if(!memcmp(&reinterpret_cast<TOKEN_STATISTICS*>(stats1.data())->AuthenticationId,&reinterpret_cast<TOKEN_STATISTICS*>(stats2.data())->AuthenticationId,sizeof(LUID)))
            throw Failure{"distinct-logon-required",ERROR_INVALID_DATA};
        auto groups2=Info(other.h,TokenLogonSid);
        Desktop second;second.Make(SidText(reinterpret_cast<TOKEN_GROUPS*>(groups2.data())->Groups[0].Sid),SidText(package.p));
        test("persistent-second-logon",L"reg-read",other.h,second,0);
        test("lock",L"cng",primary.h,desktop,0,&guard);
        test("read-locked",L"reg-read",other.h,second,0);
        for(const auto* operation:{L"set-root",L"create",L"child-set",L"dacl",L"child-dacl",L"owner",L"child-owner",L"root-delete",L"child-delete"}){
            wstring op=operation;std::string label(op.begin(),op.end());op=L"reg-"+op;
            test(label.c_str(),op.c_str(),other.h,second,ERROR_ACCESS_DENIED);
        }
        test("managed",L"managed",other.h,second,0);
        test("nested",L"tree",other.h,second,0);
        test("restore-fresh",L"cng",other.h,second,0,&guard,true);
        test("cleanup",L"reg-cleanup",other.h,second,0);
        guard.CloseHandles();registered.Remove();
        fprintf(report.get(),"private-cleanup profile=restored-removed\n");fflush(report.get());
        // A separately owned profile measures deregistration without ACL
        // restoration. The successful package create must yield its exact SID.
        auto alternate=FixtureText(root,false);alternate.back()=alternate.back()==L'a'?L'b':L'a';
        PSID alternateSid=nullptr;
        HRESULT derived=DeriveAppContainerSidFromAppContainerName(alternate.c_str(),&alternateSid);
        if(FAILED(derived))throw Failure{"derive-sealed-deregister-profile",static_cast<DWORD>(derived)};
        struct OwnSid{PSID p;~OwnSid(){FreeSid(p);}} alternateOwner{alternateSid};
        RegisteredProfile sealed(primary.h);sealed.Create(root,alternateSid,report.get(),alternate);
        Desktop sealedDesk;sealedDesk.Make(logonName,SidText(alternateSid));
        auto sealedEnv=StandardEnvironment(root,sealed.workspace);PrivateRegistry::Guard secondGuard;secondGuard.report=report.get();
        auto secondTest=[&](const wchar_t* op,PrivateRegistry::Guard* policy,int phase){
            DWORD pid=0,attest=0;DWORD result=Probe(primary.h,alternateSid,true,op,root,sealed.workspace,sealedDesk.name.c_str(),sealedEnv.data(),pid,attest,true,nullptr,false,cap,policy,phase);
            if(result||!pid||!attest)throw Failure{"separate-sealed-profile-setup",result};
        };
        secondTest(L"cng",&secondGuard,2);secondTest(L"reg-seed",nullptr,0);secondTest(L"cng",&secondGuard,0);
        secondGuard.CloseHandles();
        try {sealed.Remove();}catch(...){secondTest(L"cng",&secondGuard,1);throw;}
        fprintf(report.get(),"private-cleanup profile=sealed-removed\n");
        return 0;
    } catch (const Failure& e) {
        fprintf(report.get(),"failure stage=%s code=%lu\n",e.stage,e.error); return 1;
    }
}
}
int wmain(int argc,wchar_t** argv) {
    if(argc==3&&!wcscmp(argv[1],L"--tree-trace")){
        std::wstring value=argv[2];if(value.empty()||value.size()>20||value.find_first_not_of(L"0123456789")!=std::wstring::npos)return ERROR_INVALID_PARAMETER;
        try{return Child(argv[1],reinterpret_cast<HANDLE>(_wcstoui64(value.c_str(),nullptr,10)));}catch(const Failure& e){return 0x24000000u|e.error;}
    }
    if(argc==5 && !wcscmp(argv[1],L"--relay")){try{return Relay(argv[2],argv[3],argv[4]);}catch(const Failure& e){return e.error|0x24000000u;}}
    if(argc==2 && wcsncmp(argv[1],L"--",2)==0 && wcscmp(argv[1],L"--matrix")) {try {return Child(argv[1]);} catch (...) {return 0x25000000;} }
    if(argc==2 && !wcscmp(argv[1],L"--matrix")) { try { return Matrix(); } catch (...) {return 2;} }
    return 3;
}
