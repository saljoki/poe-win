// Closing stdin releases the kernel file lock, including on abrupt channel death.
import {spawn} from 'node:child_process'
export function lease(exe, args) {
  return new Promise(resolve => {
    const child = spawn(exe, args, {stdio:['pipe','pipe','ignore'],windowsHide:true})
    let held = false
    let received = ''
    child.stdout.setEncoding('utf8').on('data', part => {
      received += part
      if (received.trim() === 'held') { held = true; resolve(true) }
    })
    child.once('error', () => resolve(false))
    child.once('exit', () => { if (held) process.exit(1); resolve(false) })
  })
}
