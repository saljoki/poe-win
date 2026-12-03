// Feed the actual synthetic HTTP response bytes into the frozen C# decoder.
import {fakeRoomService,roomId} from './fake.mjs';
import {prefix} from '../../src/Poe.Collaboration.Web/wwwroot/api.mjs';
const origin='http://127.0.0.1:8199';
const handle=fakeRoomService(origin);
for(const [type,path] of [['agents','/agents'],['rooms','/rooms'],['room','/rooms/'+roomId],
  ...[roomId,'12000000-0000-4000-8000-000000000002'].flatMap(id=>['messages','events'].map(type=>[type,'/rooms/'+id+'/'+type]))]){
  const response=await handle(new Request(origin+prefix+path),true);
  if(!response.ok)throw new Error(path+' failed');
  process.stdout.write(type+' '+await response.text()+'\n');
}
