// Optional UI acceptance. Use an already installed Playwright and Chromium. No downloads.
const assert=require('node:assert/strict');
const {chromium}=require('playwright');
(async()=>{
  const {demo}=await import('./demo.mjs');
  const browser=await chromium.launch({executablePath:process.env.CHROMIUM_EXECUTABLE || undefined,headless:true});
  try {
    for (const width of [390,1280]) {
      const instance=await demo(), page=await browser.newPage({viewport:{width,height:850}});
      const external=[], errors=[];
      page.on('pageerror',e=>errors.push(e.message));
      await page.route('**/*',route=>new URL(route.request().url()).origin===instance.origin ? route.continue() : (external.push(route.request().url()),route.abort()));
      try {
        await page.clock.install();
        const pauseReason=width===390?'hostStopped':'turnUnknown';
        await page.route('**/rooms/*/events?*',async route=>{
          const response=await route.fetch(), body=await response.json();
          for(const row of body.data.items) if(row.reason==='operatorStart') Object.assign(row,{state:'paused',reason:pauseReason});
          await route.fulfill({response,json:body});
        });
        await page.goto(instance.url);
        await page.getByRole('heading',{name:'A durable handoff'}).waitFor();
        const facts=page.getByRole('heading',{name:'Room budget',exact:true});
        if(width===390) {
          // A phone reads the conversation first. Its facts are one press away, and a wider window always shows them.
          assert.equal(await facts.isVisible(),false);
          assert.equal(await page.locator('#room-facts > summary').innerText(),'Budget and activity');
          await page.setViewportSize({width:850,height:390});await facts.waitFor();
          await page.setViewportSize({width,height:850});
          await page.locator('#room-facts > summary').click();await facts.waitFor({state:'hidden'});
          await page.setViewportSize({width:850,height:390});await facts.waitFor();
          await page.setViewportSize({width,height:850});
        }
        assert.equal(await facts.isVisible(),true);
        await page.locator('#events').getByText(width===390?/Host stopped during the turn/:/Provider reported an unknown turn outcome/).waitFor();
        const injected='<img src=x onerror="document.body.dataset.injected=1">';
        await page.getByRole('textbox',{name:'Message',exact:true}).fill(injected);
        await page.getByLabel('Message type').selectOption('evidence');
        await page.getByLabel('Send to').selectOption({label:'Reviewer'});
        const posted=page.waitForResponse(r=>r.request().method()==='POST' && r.url().endsWith('/messages'));
        await page.getByRole('button',{name:'Send message'}).click();
        await page.getByText(injected,{exact:true}).waitFor();
        assert.equal(await page.locator('#messages img').count(),0);
        assert.match(await page.locator('article').filter({hasText:injected}).innerText(),/Operator[\s\S]*Evidence/);
        // The number that rooms-channel approve and /room show use.
        const number=(await (await posted).json()).data.version;
        assert.equal(await page.locator('article').filter({hasText:injected}).getByText(new RegExp('^Message '+number+' · ')).count(),1);
        assert.equal(await page.getByText('to Reviewer',{exact:true}).count(),1);
        assert.match(await page.locator('#budget').innerText(),/72/);
        await page.route('**/api/v1/collaboration/rooms/*/pause', async route=>{
          const sent=route.request().postDataJSON().data;
          const other=await page.request.post(route.request().url().replace(/pause$/,'messages'),{
            headers:{Origin:instance.origin,'X-Poe-Operator':'1'},data:{schemaVersion:1,data:{expectedVersion:sent.expectedVersion,
              idempotencyKey:require('node:crypto').randomUUID(),recipientIds:[],kind:'question',replyTo:null,content:'Concurrent operator edit'}}});
          assert.equal(other.status(),200);await route.continue();
        },{times:1});
        await page.getByRole('button',{name:'Pause',exact:true}).click();
        await page.getByRole('alert').filter({hasText:'The room changed'}).waitFor();
        await page.getByText('Concurrent operator edit',{exact:true}).waitFor();
        // Deliver the POST, lose its response, and let a normal poll discover its committed version.
        const pauseBodies=[];
        await page.route('**/rooms/*/pause',async route=>{
          pauseBodies.push(route.request().postDataJSON().data);
          if(pauseBodies.length===1){assert.equal((await route.fetch()).status(),200);await route.abort();}
          else await route.continue();
        });
        await page.getByRole('button',{name:'Pause',exact:true}).click();
        await page.getByRole('button',{name:'Resume',exact:true}).click();
        await page.getByRole('button',{name:'Pause',exact:true}).click();
        await page.getByRole('button',{name:'Resume',exact:true}).waitFor();
        assert.equal(pauseBodies.length,2);assert.notEqual(pauseBodies[0].idempotencyKey,pauseBodies[1].idempotencyKey);
        assert.ok(pauseBodies[1].expectedVersion>pauseBodies[0].expectedVersion);
        const repeated='Please continue';
        const repeatedBodies=[], unchangedBodies=[];
        await page.route('**/rooms/*/messages',async route=>{
          if(route.request().method()==='POST'){
            const body=route.request().postDataJSON().data;
            if(body.content===repeated){
              repeatedBodies.push(body);
              if(repeatedBodies.length===1){assert.equal((await route.fetch()).status(),200);await route.abort();return;}
            }
            if(body.content==='Retry unchanged'){
              unchangedBodies.push(body);
              if(unchangedBodies.length===1){await route.abort();return;}
            }
          }
          await route.continue();
        });
        const submit=async value=>{
          await page.getByRole('textbox',{name:'Message',exact:true}).fill(value);
          await page.getByRole('button',{name:'Send message'}).click();
        };
        const policyDenial=route=>route.fulfill({status:403,contentType:'application/json',
          body:JSON.stringify({schemaVersion:1,data:{code:'denied',detail:'server-only fixture detail'}})});
        await page.route('**/rooms/*/messages',policyDenial,{times:1});
        await submit('Review this example token.');
        const hint='If the text contains a key or token, remove it and try again.';
        await page.getByRole('alert').filter({hasText:hint}).waitFor();
        assert.equal(await page.locator('#message').inputValue(),'Review this example token.');
        assert.equal(await page.getByText('server-only fixture detail').count(),0);
        const oversized='ا'.repeat(8193);
        const refused=page.waitForResponse(r=>r.request().method()==='POST' && r.url().endsWith('/messages') && r.status()===413);
        await submit(oversized);
        await refused;
        await page.getByRole('alert').filter({hasText:'16,384 UTF-8 bytes after JSON escaping'}).waitFor();
        assert.equal(await page.getByRole('textbox',{name:'Message',exact:true}).inputValue(),oversized);
        await submit(repeated);
        await page.getByText(repeated,{exact:true}).waitFor();
        await submit('Different request');await page.getByText('Different request',{exact:true}).waitFor();
        await submit(repeated);await page.getByText(repeated,{exact:true}).nth(1).waitFor();
        assert.notEqual(repeatedBodies[0].idempotencyKey,repeatedBodies[1].idempotencyKey);
        // The polls fail too until the message has been read: the next one that succeeds clears it.
        const drop=route=>route.abort();
        await page.route('**/agents?*',drop);
        await submit('Retry unchanged');
        await page.getByRole('alert').filter({hasText:'Connection interrupted'}).waitFor();
        await page.unroute('**/agents?*',drop);
        await submit('Retry unchanged');await page.getByText('Retry unchanged',{exact:true}).waitFor();
        assert.deepEqual(unchangedBodies[0],unchangedBodies[1]);
        await page.getByRole('button',{name:/Release checklist/}).click();
        await page.getByText('Keep the release checklist short and assign an owner to each check.',{exact:true}).last().waitFor();
        assert.equal(await page.getByRole('button',{name:'Send message'}).isDisabled(),true);
        assert.equal(await page.locator('article').getByText('System',{exact:true}).count(),1);
        const guide=page.locator('#messages article').filter({has:page.getByText('Engine-assembled quotation from Planner',{exact:true})});
        const direct=page.locator('#messages article').filter({has:page.getByText('Planner',{exact:true})});
        const quotedText='Unresolved positions from this participant:\nCheck <img src=x onerror=alert(1)> before release.';
        assert.equal(await guide.locator('p').textContent(),quotedText);
        assert.equal(await direct.locator('p').textContent(),quotedText);
        assert.equal(await page.locator('#messages img').count(),0);
        await page.getByRole('button',{name:'New room'}).click();
        const dialog=page.getByRole('dialog',{name:'New room'});
        assert.equal(await page.getByLabel('Room name').evaluate(e=>e===document.activeElement),true);
        await page.keyboard.press('Escape');
        assert.equal(await dialog.isVisible(),false);
        assert.equal(await page.getByRole('button',{name:'New room'}).evaluate(e=>e===document.activeElement),true);
        await page.keyboard.press('Enter');
        await dialog.getByLabel('Room name').fill('Reading group');
        await dialog.getByLabel('Atlas fixture',{exact:true}).check();
        await dialog.getByLabel('Room role for Atlas fixture').fill('é'.repeat(65));
        await dialog.getByLabel('Finch fixture',{exact:true}).check();
        await dialog.getByLabel('Room role for Finch fixture').fill('Challenger');
        assert.deepEqual(await dialog.locator('#mode option').allTextContents(),['Roundtable']);
        await dialog.getByRole('button',{name:'Create room'}).click();
        await dialog.getByText(/128 UTF-8 bytes/).waitFor();
        await dialog.getByLabel('Room role for Atlas fixture').fill('é'.repeat(64));
        await dialog.getByLabel('Rounds',{exact:true}).fill('2');
        await page.route('**/api/v1/collaboration/rooms',policyDenial,{times:1});
        await dialog.getByRole('button',{name:'Create room'}).click();
        await dialog.getByText(hint,{exact:false}).waitFor();
        assert.equal(await dialog.getByLabel('Room name').inputValue(),'Reading group');
        await dialog.getByRole('button',{name:'Create room'}).click();
        await page.getByRole('heading',{name:'Reading group'}).waitFor();
        assert.equal(await page.locator('#messages > :not([role=listitem])').count(),0);
        assert.equal(await page.locator('#count').getAttribute('aria-live'),'polite');
        await submit('Initial brief');await page.getByText('Initial brief',{exact:true}).waitFor();
        await page.getByRole('button',{name:'Start',exact:true}).click();
        await page.getByRole('button',{name:'Pause',exact:true}).waitFor();
        await page.getByRole('button',{name:'Cancel',exact:true}).click();
        await page.locator('#room-state').getByText('Cancelled',{exact:true}).waitFor();
        assert.equal(await page.locator('#room-state').getAttribute('data-state'),'cancelled');
        assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
        assert.equal(await page.getByRole('navigation',{name:'Rooms',exact:true}).isVisible(),true);
        const missing='ffffffff-ffff-4fff-8fff-ffffffffffff';
        let missingReads=0;
        await page.route('**/rooms/'+missing,route=>{missingReads++;return route.continue();});
        await page.goto(instance.origin+'/collaboration/#'+missing);
        await page.getByRole('alert').filter({hasText:'This room is unavailable.'}).waitFor();
        await page.getByRole('heading',{name:'Your workspace'}).waitFor();
        assert.equal(new URL(page.url()).hash,'');
        await page.clock.runFor(6000);
        assert.equal(missingReads,1);assert.equal(await page.locator('#connection').innerText(),'Connected');
        await page.route('**/agents?*',route=>route.abort());
        await page.clock.runFor(3000);await page.getByText('Disconnected',{exact:true}).waitFor();
        assert.deepEqual(errors,[]);assert.deepEqual(external,[]);
        console.log('PASS synthetic operator creation, direct message, XSS text, state controls, results and viewport at '+width+'px');
      } finally {await page.close();await instance.close();}
    }
  } finally {await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
