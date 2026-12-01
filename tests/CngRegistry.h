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
    if(op==L"owner")access=READ_CONTROL|WRITE_OWNER;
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
    if(op==L"absent"){
        DWORD n=0;LONG err=RegQueryValueExW(base.h,value,nullptr,nullptr,nullptr,&n);
        return err==ERROR_FILE_NOT_FOUND?0:err?err:ERROR_ALREADY_EXISTS;
    }
    if(op==L"read"){
        if(DWORD err=CheckValue(base.h))return err;
        Key child;LONG err=RegOpenKeyExW(base.h,childName,REG_OPTION_OPEN_LINK,KEY_QUERY_VALUE,&child.h);
        return err?err:CheckValue(child.h);
    }
    if(op==L"set-root")return Write(base.h,blocked);
    if(op==L"root-delete")return 0; // never remove the fixture root in the mutation probe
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
    if(op==L"owner"||op==L"child-owner"){
        Key sub;HKEY chosen=base.h;
        if(op==L"child-owner"){LONG err=RegOpenKeyExW(base.h,childName,REG_OPTION_OPEN_LINK,READ_CONTROL|WRITE_OWNER,&sub.h);if(err)return err;chosen=sub.h;}
        DWORD n=0;RegGetKeySecurity(chosen,OWNER_SECURITY_INFORMATION,nullptr,&n);if(!n||n>65536)return ERROR_INVALID_DATA;
        Bytes saved(n);LONG err=RegGetKeySecurity(chosen,OWNER_SECURITY_INFORMATION,saved.data(),&n);
        return err?err:RegSetKeySecurity(chosen,OWNER_SECURITY_INFORMATION,saved.data());
    }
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
    struct Node {wstring path;Key handle;Bytes before,locked;bool applied=false;};
    std::vector<wstring> pristine;
    std::vector<std::unique_ptr<Node>> nodes;
    FILE* report{};Handle recoveryIdentity;
    static HKEY OpenFromToken(HANDLE subject) {
        Check(ImpersonateLoggedOnUser(subject),"impersonate-registry-package");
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
    static HKEY OpenFresh(HANDLE process){
        Handle token;Check(OpenProcessToken(process,TOKEN_QUERY|TOKEN_DUPLICATE,&token.h),"open-registry-package-token");
        return OpenFromToken(token.h);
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
        // Deny the mutation mask only to this install's exact package. An
        // OWNER RIGHTS read-control ACE suppresses ownership's implicit
        // WRITE_DAC without denying rights already granted to the plain owner.
        EXPLICIT_ACCESSW rules[2]{};
        rules[0].grfAccessMode=DENY_ACCESS;
        rules[0].grfAccessPermissions=KEY_SET_VALUE|KEY_CREATE_SUB_KEY|KEY_CREATE_LINK|DELETE|WRITE_DAC|WRITE_OWNER;
        BuildTrusteeWithSidW(&rules[0].Trustee,package);
        rules[1].grfAccessMode=GRANT_ACCESS;rules[1].grfAccessPermissions=READ_CONTROL;
        BuildTrusteeWithSidW(&rules[1].Trustee,ownerRights.p);
        PSID owner=nullptr;Check(GetSecurityDescriptorOwner(saved.data(),&owner,&def)&&owner,"private-registry-owner");
        DWORD trustees=(EqualSid(owner,user)||EqualSid(owner,package))?2:1;
        Local next;Status(SetEntriesInAclW(trustees,rules,old,reinterpret_cast<PACL*>(&next.p)),"construct-private-registry-dacl");
        SECURITY_DESCRIPTOR sd;Check(InitializeSecurityDescriptor(&sd,SECURITY_DESCRIPTOR_REVISION),"initialize-private-registry-dacl");
        Check(SetSecurityDescriptorDacl(&sd,TRUE,static_cast<PACL>(next.p),FALSE),"attach-private-registry-dacl");
        Status(RegSetKeySecurity(key,DACL_SECURITY_INFORMATION,&sd),"apply-private-registry-dacl");
    }
    static void CheckLink(HKEY key){
        DWORD type=0;LONG err=RegQueryValueExW(key,L"SymbolicLinkValue",nullptr,&type,nullptr,nullptr);
        if(err!=ERROR_FILE_NOT_FOUND)throw Failure{"private-registry-link-refused",static_cast<DWORD>(err)};
    }
    static void Walk(HKEY parent,const wstring& path,unsigned depth,std::vector<wstring>& paths) {
        CheckLink(parent);
        if(depth>4||paths.size()>=32)throw Failure{"private-registry-census-bound",ERROR_BUFFER_OVERFLOW};
        paths.push_back(path);
        DWORD count=0;Status(RegQueryInfoKeyW(parent,nullptr,nullptr,nullptr,&count,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr),"count-owned-registry-children");
        if(count>32)throw Failure{"private-registry-child-bound",count};
        for(DWORD i=0;i<count;i++){
            wchar_t name[129]{};DWORD n=129;
            Status(RegEnumKeyExW(parent,i,name,&n,nullptr,nullptr,nullptr,nullptr),"enumerate-owned-registry-child");
            if(!n||n>128||wcschr(name,L'\\'))throw Failure{"invalid-private-key-name",ERROR_INVALID_DATA};
            Key sub;Status(RegOpenKeyExW(parent,name,REG_OPTION_OPEN_LINK,KEY_READ,&sub.h),"open-unfollowed-registry-child");
            Walk(sub.h,path.empty()?name:path+L"\\"+name,depth+1,paths);
        }
    }
    static std::vector<wstring> Census(HKEY root) {std::vector<wstring> r;Walk(root,L"",0,r);std::sort(r.begin(),r.end());return r;}
    void Before(HANDLE process){
        Key scoped;scoped.h=OpenFresh(process);pristine=Census(scoped.h);
        if(std::any_of(pristine.begin(),pristine.end(),[](const auto& s){return !_wcsicmp(s.c_str(),childName);}))throw Failure{"preexisting-fixture-subkey",ERROR_ALREADY_EXISTS};
        fprintf(report,"private-census pristine=%zu\n",pristine.size());fflush(report);
    }
    static HKEY OpenRelative(HKEY root,const wstring& path) {
        // Reopen strictly one component at a time; never let an intermediate
        // symbolic key resolve a path outside this package.
        HKEY prior=root;size_t start=0;
        do{
            auto stop=path.find(L'\\',start);
            auto component=path.substr(start,stop-start);
            Key next;
            LONG err=RegOpenKeyExW(prior,component.c_str(),REG_OPTION_OPEN_LINK,KEY_READ|WRITE_DAC,&next.h);
            if(prior!=root)RegCloseKey(prior);
            Status(err,"acquire-owned-registry-node");CheckLink(next.h);
            if(next.h==root)throw Failure{"nonindependent-private-handle",ERROR_INVALID_HANDLE};
            prior=next.h;next.h=nullptr;
            if(stop==wstring::npos)break;
            start=stop+1;
        }while(true);
        return prior;
    }
    static PSID Owner(Bytes& sd){PSID who=nullptr;BOOL def=FALSE;Check(GetSecurityDescriptorOwner(sd.data(),&who,&def)&&who,"read-private-key-owner");return who;}
    static bool SameSecurity(Bytes& a,Bytes& b){
        if(!EqualSid(Owner(a),Owner(b)))return false;
        BOOL p1=FALSE,p2=FALSE,d=FALSE;PACL x=nullptr,y=nullptr;
        if(!GetSecurityDescriptorDacl(a.data(),&p1,&x,&d)||!GetSecurityDescriptorDacl(b.data(),&p2,&y,&d)||p1!=p2||!x||!y)return false;
        return x->AclSize==y->AclSize && memcmp(x,y,x->AclSize)==0;
    }
    void Apply(HANDLE process,PSID user,PSID package){
        Check(OpenProcessToken(process,TOKEN_QUERY|TOKEN_DUPLICATE,&recoveryIdentity.h),"retain-authenticated-recovery-identity");
        Key scoped;scoped.h=OpenFresh(process);Status(CheckValue(scoped.h),"private-root-ownership-canary");
        auto expected=pristine;expected.push_back(childName);std::sort(expected.begin(),expected.end());
        if(Census(scoped.h)!=expected)throw Failure{"private-registry-inventory-changed",ERROR_INVALID_DATA};
        // Descendants first. Keep one no-follow handle, DACL and owner per
        // node until verification/cleanup. No rights are newly granted.
        std::sort(expected.begin(),expected.end(),[](const auto& a,const auto& b){return a.size()>b.size();});
        for(const auto& name:expected){
            auto node=std::make_unique<Node>();node->path=name;node->handle.h=OpenRelative(scoped.h,name);
            if(name==childName)Status(CheckValue(node->handle.h),"private-child-ownership-canary");
            node->before=Snapshot(node->handle.h);auto who=Owner(node->before);
            const char* kind=EqualSid(who,user)?"worker":EqualSid(who,package)?"package":IsWellKnownSid(who,WinLocalSystemSid)?"system":IsWellKnownSid(who,WinBuiltinAdministratorsSid)?"administrators":"other";
            fprintf(report,"private-node index=%zu owner=%s\n",nodes.size(),kind);fflush(report);
            if(!strcmp(kind,"other"))throw Failure{"unrecognized-private-registry-owner",ERROR_INVALID_OWNER};
            nodes.push_back(std::move(node));
        }
        for(auto& n:nodes){Deny(n->handle.h,n->before,user,package);n->applied=true;n->locked=Snapshot(n->handle.h);}
    }
    void RestoreFresh(HANDLE process){
        Key scoped;scoped.h=process?OpenFresh(process):OpenFromToken(recoveryIdentity.h);Status(CheckValue(scoped.h),"reacquired-root-canary");
        auto expected=pristine;expected.push_back(childName);std::sort(expected.begin(),expected.end());
        if(Census(scoped.h)!=expected)throw Failure{"retirement-inventory-changed",ERROR_INVALID_DATA};
        for(auto& n:nodes) {
            Key fresh;fresh.h=OpenRelative(scoped.h,n->path);auto current=Snapshot(fresh.h);
            if(!SameSecurity(current,n->locked))throw Failure{"private-node-security-changed",ERROR_INVALID_SECURITY_DESCR};
            Status(RegSetKeySecurity(fresh.h,DACL_SECURITY_INFORMATION,n->before.data()),"restore-exact-private-node");
            auto restored=Snapshot(fresh.h);if(!SameSecurity(restored,n->before))throw Failure{"private-node-restore-mismatch",ERROR_INVALID_SECURITY_DESCR};
            n->applied=false;
        }
    }
    void CloseHandles(){for(auto& n:nodes)if(n->handle.h){RegCloseKey(n->handle.h);n->handle.h=nullptr;}}
    ~Guard(){for(auto& n:nodes)if(n->applied&&n->handle.h)RegSetKeySecurity(n->handle.h,DACL_SECURITY_INFORMATION,n->before.data());}
};
}
