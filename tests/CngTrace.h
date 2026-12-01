// Fixed-PID, memory-only diagnostic. No event text or command lines leave the callback.
namespace NestedTrace {
const GUID file={0xedd08927,0x9cc4,0x4e65,{0xb9,0x70,0xc2,0x56,0x0f,0xb5,0xc2,0x89}};
const GUID registry={0x70eb4f03,0xc1de,0x4f73,{0xa0,0x51,0x33,0xd1,0x3d,0x54,0x13,0xbd}};
const GUID marker={0x17057f12,0x4780,0x44a0,{0xa5,0xa4,0x20,0xea,0x73,0x59,0xfc,0x7b}};
struct Mark {
    REGHANDLE h{};
    Mark(){EventRegister(&marker,nullptr,nullptr,&h);}
    ~Mark(){if(h)EventUnregister(h);}
    void Send(USHORT id) {EVENT_DESCRIPTOR e{};e.Id=id;e.Level=TRACE_LEVEL_INFORMATION;if(h)EventWrite(h,&e,0,nullptr);}
};
struct Event {LONGLONG when;ULONG status;const char* family;const char* op;};
struct Session {
    TRACEHANDLE control{},stream=INVALID_PROCESSTRACE_HANDLE;
    Handle clockRead,clockWrite;
    void PrepareClock(){
        SECURITY_ATTRIBUTES a{sizeof(a),nullptr,TRUE};
        Check(CreatePipe(&clockRead.h,&clockWrite.h,&a,64),"create-trace-clock-pipe");
        Check(SetHandleInformation(clockRead.h,HANDLE_FLAG_INHERIT,0),"make-clock-read-private");
    }
    void ReadClock() {
        DWORD available=0,n=0;LARGE_INTEGER times[2]{};
        if(PeekNamedPipe(clockRead.h,nullptr,0,nullptr,&available,nullptr)&&available==sizeof(times)&&
           ReadFile(clockRead.h,times,sizeof(times),&n,nullptr)&&n==sizeof(times)&&times[0].QuadPart>0&&times[1].QuadPart>=times[0].QuadPart){
            begin=times[0].QuadPart;end=times[1].QuadPart;
        }
    }
    struct Settings {EVENT_TRACE_PROPERTIES p;wchar_t name[80];} settings{};
    DWORD pid{},startError{},pumpError{};std::wstring name;std::thread pump;
    LONGLONG begin{},end{};ULONG callbacks{},opens{},paired{},registryRows{},unclassified{},drop{};
    std::map<ULONGLONG,const char*> irps;
    std::vector<Event> denied;
    static Bytes Value(EVENT_RECORD* e,const wchar_t* field,size_t cap) {
        PROPERTY_DATA_DESCRIPTOR d{};d.PropertyName=reinterpret_cast<ULONGLONG>(field);d.ArrayIndex=ULONG_MAX;
        ULONG n=0;if(TdhGetPropertySize(e,0,nullptr,1,&d,&n)||!n||n>cap)return {};
        Bytes v(n);if(TdhGetProperty(e,0,nullptr,1,&d,n,v.data()))return {};return v;
    }
    static ULONGLONG Num(EVENT_RECORD* e,std::initializer_list<const wchar_t*> fields,bool& ok){
        for(auto f:fields){auto b=Value(e,f,8);if(b.size()==4||b.size()==8){ULONGLONG n=0;memcpy(&n,b.data(),b.size());ok=true;return n;}}
        ok=false;return 0;
    }
    static std::wstring Text(EVENT_RECORD* e,std::initializer_list<const wchar_t*> fields){
        for(auto f:fields){auto b=Value(e,f,2048);if(b.size()>=2 && !(b.size()%2)){std::wstring s(reinterpret_cast<const wchar_t*>(b.data()),b.size()/2);if(!s.empty()&&!s.back())s.pop_back();return s;}}
        return {};
    }
    static const char* Family(std::wstring path) {
        for(auto& c:path)c=static_cast<wchar_t>(towlower(c));
        auto has=[&](const wchar_t* s){return path.find(s)!=std::wstring::npos;};
        if(has(L"\\device\\condrv"))return "console-device";
        if(has(L"\\device\\namedpipe"))return "named-pipe";
        if(has(L"\\appcontainernamedobjects\\"))return "package-object";
        if(has(L"\\sessions\\")||has(L"\\basenamedobjects\\"))return "session-object";
        if(has(L"\\windows\\apppatch\\")||has(L"\\appcompatflags")||has(L"\\appcompatcache"))return "application-compatibility";
        if(has(L"\\image file execution options"))return "image-policy";
        if(has(L"\\appmodel\\")||has(L"\\appcontainer\\")||has(L"\\appx\\"))return "package-policy";
        if(has(L"\\poewincngprobe\\probe.exe"))return "trusted-image";
        if(has(L"\\program files\\poewincngprobe"))return "trusted-program-directory";
        if(has(L"\\appdata\\local\\packages\\"))return "package-store";
        if(has(L"\\windows\\system32\\"))return "system32";
        if(has(L"\\registry\\machine"))return "machine-registry";
        if(has(L"\\registry\\user"))return "user-registry";
        return "other";
    }
    void Record(EVENT_RECORD* e){
        if(e->EventHeader.ProcessId!=pid)return; // before even looking at payload
        ++callbacks;auto t=e->EventHeader.TimeStamp.QuadPart;auto id=e->EventHeader.EventDescriptor.Id;
        auto& provider=e->EventHeader.ProviderId;
        if(IsEqualGUID(provider,marker)){if(id==1)begin=t;if(id==2)end=t;return;}
        if(callbacks>3000){++drop;return;}
        bool ok=false;const char* family=nullptr;const char* operation=nullptr;ULONG status=0;
        if(IsEqualGUID(provider,file)){
            if(id!=12&&id!=24)return;
            auto irp=Num(e,{L"Irp",L"IrpPtr",L"IrpPointer"},ok);
            if(!ok){++unclassified;return;}
            if(id==12){++opens;if(irps.size()<512)irps[irp]=Family(Text(e,{L"FileName",L"OpenPath"}));return;}
            auto it=irps.find(irp);if(it==irps.end())return;
            family=it->second;irps.erase(it);++paired;
            status=static_cast<ULONG>(Num(e,{L"Status",L"NtStatus"},ok));operation="file-open";
        }else if(IsEqualGUID(provider,registry)){
            status=static_cast<ULONG>(Num(e,{L"Status",L"ReturnStatus"},ok));
            if(!ok){++unclassified;return;}
            ++registryRows;
            if(status!=5&&status!=0xc0000022&&status!=0x80070005)return;
            auto path=Text(e,{L"BaseName",L"BaseObjectName"});path+=L"\\"+Text(e,{L"RelativeName",L"KeyName",L"ObjectName"});
            family=Family(path);operation="registry-open";
        }else return;
        if(!ok){++unclassified;return;}
        if(status==5||status==0xc0000022||status==0x80070005){
            if(denied.size()<128)denied.push_back({t,status,family,operation});else ++drop;
        }
    }
    static void WINAPI Callback(EVENT_RECORD* e){try{static_cast<Session*>(e->UserContext)->Record(e);}catch(...){}}
    ULONG Enable(const GUID& provider,ULONGLONG keywords){
        EVENT_FILTER_DESCRIPTOR filter{};filter.Ptr=reinterpret_cast<ULONGLONG>(&pid);filter.Size=sizeof(pid);filter.Type=EVENT_FILTER_TYPE_PID;
        ENABLE_TRACE_PARAMETERS p{};p.Version=ENABLE_TRACE_PARAMETERS_VERSION_2;p.EnableFilterDesc=&filter;p.FilterDescCount=1;
        return EnableTraceEx2(control,&provider,EVENT_CONTROL_CODE_ENABLE_PROVIDER,TRACE_LEVEL_VERBOSE,keywords,0,0,&p);
    }
    void Start(DWORD target){
        pid=target;name=L"PoeWinNestedPid"+std::to_wstring(target);
        auto& p=settings.p;p.Wnode.BufferSize=sizeof(settings);p.Wnode.Flags=WNODE_FLAG_TRACED_GUID;p.Wnode.ClientContext=1;
        p.LogFileMode=EVENT_TRACE_REAL_TIME_MODE;p.BufferSize=32;p.MinimumBuffers=4;p.MaximumBuffers=8;p.FlushTimer=1;p.LoggerNameOffset=offsetof(Settings,name);
        startError=StartTraceW(&control,name.c_str(),&p);if(startError)return;
        if((startError=Enable(file,0xc0))||(startError=Enable(registry,0x3000)))return;
        EVENT_TRACE_LOGFILEW log{};log.LoggerName=name.data();
        log.ProcessTraceMode=PROCESS_TRACE_MODE_REAL_TIME|PROCESS_TRACE_MODE_EVENT_RECORD|PROCESS_TRACE_MODE_RAW_TIMESTAMP;
        log.EventRecordCallback=Callback;log.Context=this;stream=OpenTraceW(&log);
        if(stream==INVALID_PROCESSTRACE_HANDLE){startError=GetLastError();return;}
        pump=std::thread([this](){pumpError=ProcessTrace(&stream,1,nullptr,nullptr);});
    }
    void Stop() {
        if(control){ControlTraceW(control,name.c_str(),&settings.p,EVENT_TRACE_CONTROL_STOP);control=0;}
        if(pump.joinable())pump.join();
        if(stream!=INVALID_PROCESSTRACE_HANDLE){CloseTrace(stream);stream=INVALID_PROCESSTRACE_HANDLE;}
    }
    ~Session(){Stop();}
    void Report(FILE* out){
        Stop();ReadClock();
        DWORD marks=begin>0&&end>=begin?2:begin||end?1:0;
        fprintf(out,"etw-summary start=%lu pump=%lu markers=%lu callbacks=%lu opens=%lu paired=%lu registry=%lu unknown=%lu dropped=%lu lost=%lu\n",
            startError,pumpError,marks,callbacks,opens,paired,registryRows,unclassified,drop,settings.p.EventsLost);
        if(marks!=2)return;
        std::sort(denied.begin(),denied.end(),[](const Event& a,const Event& b){return a.when<b.when;});
        DWORD count=0;for(const auto& e:denied)if(e.when>=begin&&e.when<=end&&count<12){
            fprintf(out,"etw-denied ordinal=%lu operation=%s family=%s status=%lu\n",++count,e.op,e.family,e.status);}
    }
};
}
