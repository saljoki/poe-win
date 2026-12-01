import fs from 'node:fs'
import path from 'node:path'
import {serve} from '../../channels/whatsapp-protocol.mjs'
import {lease} from '../../channels/whatsapp-lease.mjs'
const base=process.env.POE_WA_BASE_URL
if (process.env.INVOCATION_ID || !/^http:\/\/127\.0\.0\.1:[0-9]+\/agent\/v1$/.test(base)) {
  console.error('refusing base URL');process.exit(2)
}
const dir=path.join(process.env.POE_HOME,'state')
serve({base,stateFile:path.join(dir,'whatsapp.json'),
  loadKey() {
    const file=path.join(process.env.POE_CONF_DIR,'whatsapp.env')
    if (!fs.existsSync(file)) return {error:'missing fixture key'}
    if (fs.statSync(file).mode & 7) return {error:'readable by others'}
    const key=fs.readFileSync(file,'utf8').trim().split('=')[1]
    return key==='replace-me'?{error:'no WHATSAPP_AGENT_API_KEY'}:{key}
  },
  lease:()=>lease('dotnet',[path.resolve(import.meta.dirname,'../PoeWin.Tests/bin/Release/net10.0/PoeWin.Tests.dll'),'--lease',dir]),
  publishStatus(){}
})
