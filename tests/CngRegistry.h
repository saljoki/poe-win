// All registry operations below start from Windows' HKEY for the verified
// AppContainer. Only fixture-owned values and one uniquely named child are used.
namespace PrivateRegistry {
constexpr wchar_t value[]=L"PoeFixturePersistence",childName[]=L"PoeFixtureChild",blocked[]=L"PoeFixtureBlocked";
constexpr DWORD sentinel=0x506f6543;
struct Key {HKEY h{};~Key(){if(h)RegCloseKey(h);}Key()=default;Key(const Key&)=delete;};
DWORD FailureCode(HRESULT hr){return HRESULT_FACILITY(hr)==FACILITY_WIN32?HRESULT_CODE(hr):static_cast<DWORD>(hr);}
void Status(LONG result,const char* what){if(result)throw Failure{what,static_cast<DWORD>(result)};}
DWORD CheckValue(HKEY h) {
    DWORD data=0,n=sizeof(data),type=0;LONG err=RegQueryValueExW(h,value,nullptr,&type,reinterpret_cast<BYTE*>(&data),&n);
    return err?err:(type==REG_DWORD&&n==sizeof(data)&&data==sentinel?0:ERROR_INVALID_DATA);
}
DWORD Write(HKEY h,const wchar_t* name){return RegSetValueExW(h,name,0,REG_DWORD,reinterpret_cast<const BYTE*>(&sentinel),sizeof(sentinel));}
DWORD Operation(const wstring& op) {
    REGSAM access=KEY_READ;
    if(op==L"seed"||op==L"cleanup")access|=KEY_SET_VALUE|KEY_CREATE_SUB_KEY;
    if(op==L"set-root")access=KEY_SET_VALUE;
    if(op==L"root-delete")access=DELETE;
    if(op==L"owner")access=WRITE_OWNER;
    if(op==L"dacl")access=READ_CONTROL|WRITE_DAC;
    Key base;HRESULT hr=GetAppContainerRegistryLocation(access,&base.h);
    if(FAILED(hr))return FailureCode(hr);
    if(op==L"seed"){
        if(DWORD err=Write(base.h,value))return err;
        Key child;DWORD created=0;
        LONG err=RegCreateKeyExW(base.h,childName,0,nullptr,0,KEY_READ|KEY_WRITE,nullptr,&child.h,&created);
        if(err||created!=REG_CREATED_NEW_KEY)return err?err:ERROR_ALREADY_EXISTS;
        return Write(child.h,value);
    }
    if(op==L"read"){
        if(DWORD err=CheckValue(base.h))return err;
        Key child;LONG err=RegOpenKeyExW(base.h,childName,REG_OPTION_OPEN_LINK,KEY_QUERY_VALUE,&child.h);
        return err?err:CheckValue(child.h);
    }
    if(op==L"set-root")return Write(base.h,blocked);
    if(op==L"root-delete"||op==L"owner")return 0; // access masks alone are the requested negative
    if(op==L"dacl"||op==L"child-dacl"){
        Key child;HKEY chosen=base.h;
        if(op==L"child-dacl"){LONG err=RegOpenKeyExW(base.h,childName,REG_OPTION_OPEN_LINK,READ_CONTROL|WRITE_DAC,&child.h);if(err)return err;chosen=child.h;}
        DWORD n=0;RegGetKeySecurity(chosen,DACL_SECURITY_INFORMATION,nullptr,&n);if(!n||n>65536)return ERROR_INVALID_DATA;
        Bytes saved(n);LONG err=RegGetKeySecurity(chosen,DACL_SECURITY_INFORMATION,saved.data(),&n);
        return err?err:RegSetKeySecurity(chosen,DACL_SECURITY_INFORMATION,saved.data());
    }
    if(op==L"create"){
        Key created;DWORD disposition=0;return RegCreateKeyExW(base.h,blocked,0,nullptr,0,KEY_READ,nullptr,&created.h,&disposition);
    }
    if(op==L"child-owner"){Key child;return RegOpenKeyExW(base.h,childName,REG_OPTION_OPEN_LINK,WRITE_OWNER,&child.h);}
    if(op==L"child-set"){
        Key child;LONG err=RegOpenKeyExW(base.h,childName,REG_OPTION_OPEN_LINK,KEY_SET_VALUE,&child.h);
        return err?err:Write(child.h,blocked);
    }
    if(op==L"child-delete")return RegDeleteKeyExW(base.h,childName,0,0);
    if(op==L"cleanup"){
        LONG err=RegDeleteValueW(base.h,value);if(err)return err;
        err=RegDeleteKeyExW(base.h,childName,0,0);if(err&&err!=ERROR_FILE_NOT_FOUND)return err;
        err=RegDeleteKeyExW(base.h,blocked,0,0);if(err&&err!=ERROR_FILE_NOT_FOUND)return err;
        err=RegDeleteValueW(base.h,blocked);return err==ERROR_FILE_NOT_FOUND?0:err;
    }
    return ERROR_INVALID_PARAMETER;
}
struct Guard {
    // Never persist a raw HKEY or a system registry path. These retained handles
    // permit recovery even if the tested ACL prevents later API discovery.
    Key root,child;Bytes rootBefore,childBefore;bool rootApplied=false,childApplied=false;
    FILE* report{};
    static HKEY OpenFresh(HANDLE process) {
        Handle subject;Check(OpenProcessToken(process,TOKEN_QUERY|TOKEN_DUPLICATE,&subject.h),"open-registry-package-token");
        Check(ImpersonateLoggedOnUser(subject.h),"impersonate-registry-package");
        Key scoped;HRESULT hr=GetAppContainerRegistryLocation(KEY_READ,&scoped.h);
        Check(RevertToSelf(),"restore-after-registry-discovery");
        if(FAILED(hr))throw Failure{"discover-private-registry",FailureCode(hr)};
        // Re-open this precise OS-supplied object as SYSTEM. This changes the
        // requested HANDLE access only; it does not mutate any security policy.
        HKEY admin=nullptr;
        Status(RegOpenKeyExW(scoped.h,L"",REG_OPTION_OPEN_LINK,KEY_READ|WRITE_DAC,&admin),"reopen-exact-private-registry");
        if(admin==scoped.h)scoped.h=nullptr;
        return admin;
    }
    static Bytes Snapshot(HKEY key){
        DWORD n=0;auto flags=DACL_SECURITY_INFORMATION|OWNER_SECURITY_INFORMATION;
        LONG err=RegGetKeySecurity(key,flags,nullptr,&n);
        if(err!=ERROR_INSUFFICIENT_BUFFER||!n||n>65536)throw Failure{"size-private-registry-security",static_cast<DWORD>(err)};
        Bytes sd(n);Status(RegGetKeySecurity(key,flags,sd.data(),&n),"read-private-registry-security");return sd;
    }
    static void Deny(HKEY key,Bytes& saved,PSID user,PSID package){
        BOOL present=FALSE,def=FALSE;PACL old=nullptr;Check(GetSecurityDescriptorDacl(saved.data(),&present,&old,&def),"original-registry-dacl");
        if(!present||!old)throw Failure{"unexpected-private-registry-dacl",ERROR_INVALID_DATA};
        Local ownerRights;Check(ConvertStringSidToSidW(L"S-1-3-4",reinterpret_cast<PSID*>(&ownerRights.p)),"owner-rights-sid");
        // Denial only. OWNER RIGHTS prevents an owning ordinary user from
        // using the implicit owner WRITE_DAC permission on these two keys.
        PSID subject[]={user,package,ownerRights.p};
        EXPLICIT_ACCESSW rules[3]{};
        for(unsigned i=0;i<3;i++){
            rules[i].grfAccessMode=DENY_ACCESS;
            rules[i].grfAccessPermissions=i==2?WRITE_DAC:KEY_SET_VALUE|KEY_CREATE_SUB_KEY|KEY_CREATE_LINK|DELETE|WRITE_DAC|WRITE_OWNER;
            rules[i].grfInheritance=NO_INHERITANCE;
            BuildTrusteeWithSidW(&rules[i].Trustee,subject[i]);
        }
        Local next;Status(SetEntriesInAclW(3,rules,old,reinterpret_cast<PACL*>(&next.p)),"construct-private-registry-dacl");
        SECURITY_DESCRIPTOR sd;Check(InitializeSecurityDescriptor(&sd,SECURITY_DESCRIPTOR_REVISION),"initialize-private-registry-dacl");
        Check(SetSecurityDescriptorDacl(&sd,TRUE,static_cast<PACL>(next.p),FALSE),"attach-private-registry-dacl");
        Status(RegSetKeySecurity(key,DACL_SECURITY_INFORMATION,&sd),"apply-private-registry-dacl");
    }
    static void Children(HKEY key,bool parent){
        DWORD count=0;Status(RegQueryInfoKeyW(key,nullptr,nullptr,nullptr,&count,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr),"count-private-registry-children");
        if(count!=(parent?1u:0u))throw Failure{"unexpected-private-registry-children",count};
        DWORD type=0;LONG err=RegQueryValueExW(key,L"SymbolicLinkValue",nullptr,&type,nullptr,nullptr);
        if(err!=ERROR_FILE_NOT_FOUND)throw Failure{"private-registry-link-refused",static_cast<DWORD>(err)};
        if(parent){
            wchar_t name[128]{};DWORD n=128;Status(RegEnumKeyExW(key,0,name,&n,nullptr,nullptr,nullptr,nullptr),"check-owned-registry-child");
            if(_wcsicmp(name,childName))throw Failure{"foreign-private-registry-child",ERROR_INVALID_DATA};
        }
    }
    void Apply(HANDLE process,PSID worker,PSID package){
        root.h=OpenFresh(process);Status(CheckValue(root.h),"private-root-ownership-canary");Children(root.h,true);
        Status(RegOpenKeyExW(root.h,childName,REG_OPTION_OPEN_LINK,KEY_READ|WRITE_DAC,&child.h),"open-owned-registry-child");
        Status(CheckValue(child.h),"private-child-ownership-canary");Children(child.h,false);
        rootBefore=Snapshot(root.h);childBefore=Snapshot(child.h);
        PSID rootOwner=nullptr,childOwner=nullptr;BOOL def=FALSE;
        Check(GetSecurityDescriptorOwner(rootBefore.data(),&rootOwner,&def)&&rootOwner&&GetSecurityDescriptorOwner(childBefore.data(),&childOwner,&def)&&childOwner,"private-key-owner");
        auto ownerKind=[&](PSID sid){return EqualSid(sid,worker)?"worker":EqualSid(sid,package)?"package":
            IsWellKnownSid(sid,WinLocalSystemSid)?"system":IsWellKnownSid(sid,WinBuiltinAdministratorsSid)?"administrators":"other";};
        fprintf(report,"private-owners root=%s child=%s\n",ownerKind(rootOwner),ownerKind(childOwner));fflush(report);
        Deny(child.h,childBefore,worker,package);childApplied=true;
        Deny(root.h,rootBefore,worker,package);rootApplied=true;
    }
    void RestoreFresh(HANDLE process) {
        Key fresh;fresh.h=OpenFresh(process);Status(CheckValue(fresh.h),"reacquired-root-canary");
        Key sub;Status(RegOpenKeyExW(fresh.h,childName,REG_OPTION_OPEN_LINK,KEY_READ|WRITE_DAC,&sub.h),"reacquire-owned-registry-child");
        Status(CheckValue(sub.h),"reacquired-child-canary");
        Status(RegSetKeySecurity(sub.h,DACL_SECURITY_INFORMATION,childBefore.data()),"restore-reacquired-child-dacl");childApplied=false;
        Status(RegSetKeySecurity(fresh.h,DACL_SECURITY_INFORMATION,rootBefore.data()),"restore-reacquired-root-dacl");rootApplied=false;
    }
    ~Guard(){
        if(childApplied)RegSetKeySecurity(child.h,DACL_SECURITY_INFORMATION,childBefore.data());
        if(rootApplied)RegSetKeySecurity(root.h,DACL_SECURITY_INFORMATION,rootBefore.data());
    }
};
}
