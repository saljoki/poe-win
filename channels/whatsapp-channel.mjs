import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import {createHash} from 'node:crypto'
import {execFileSync} from 'node:child_process'
import {serve} from './whatsapp-protocol.mjs'
import {lease} from './whatsapp-lease.mjs'

if (process.platform !== 'win32') throw new Error('Windows installation required')
const configDir = import.meta.dirname
const app = path.join(configDir,'PoeWin.exe')
const statusFile = path.join(configDir,'status.json')
let key
try { key = execFileSync(app,['whatsapp-key'],{encoding:'utf8',windowsHide:true,stdio:['ignore','pipe','ignore']}).trim() }
catch { /* A channel without its key stays inert. */ }
const binding = createHash('sha256').update(key || '').digest('hex')
serve({
  base:'https://api.whatsapp.com/agent/v1',
  stateFile:path.join(os.homedir(),'AppData','Local','PoeWinWhatsApp',binding,'whatsapp.json'),
  loadKey:()=> key ? {key} : {error:'protected credential unavailable'},
  lease:() => lease(app,['whatsapp-lease']),
  publishStatus({creator,last_poll_at,last_error}) {
    // The installer grants data writes to this specific file, without delete or directory write.
    const data = JSON.stringify({creator,last_poll_at,last_error})
    // Pad to a fixed record to avoid a truncate/write window and a delete grant.
    fs.writeFileSync(statusFile,data.padEnd(512),{flag:'r+'})
  }
})
