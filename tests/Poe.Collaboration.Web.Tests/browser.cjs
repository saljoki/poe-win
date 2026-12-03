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
        await page.goto(instance.url);
        await page.getByRole('heading',{name:'A durable handoff'}).waitFor();
        const injected='<img src=x onerror="document.body.dataset.injected=1">';
        await page.getByRole('textbox',{name:'Message',exact:true}).fill(injected);
        await page.getByLabel('Send to').selectOption({label:'Reviewer'});
        await page.getByRole('button',{name:'Send message'}).click();
        await page.getByText(injected,{exact:true}).waitFor();
        assert.equal(await page.locator('#messages img').count(),0);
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
        await page.getByRole('button',{name:'Pause',exact:true}).click();
        await page.getByRole('button',{name:'Resume',exact:true}).waitFor();
        await page.getByRole('button',{name:'Resume',exact:true}).click();
        await page.getByRole('button',{name:'Pause',exact:true}).waitFor();
        await page.getByRole('button',{name:'Pause',exact:true}).click();
        await page.getByRole('button',{name:'Resume',exact:true}).waitFor();
        await page.getByRole('button',{name:/Release checklist/}).click();
        await page.getByText('Keep the release checklist short and assign an owner to each check.',{exact:true}).last().waitFor();
        assert.equal(await page.getByRole('button',{name:'Send message'}).isDisabled(),true);
        await page.getByRole('button',{name:'New room'}).click();
        const dialog=page.getByRole('dialog',{name:'New room'});
        assert.equal(await page.getByLabel('Room name').evaluate(e=>e===document.activeElement),true);
        await page.keyboard.press('Escape');
        assert.equal(await dialog.isVisible(),false);
        assert.equal(await page.getByRole('button',{name:'New room'}).evaluate(e=>e===document.activeElement),true);
        await page.keyboard.press('Enter');
        await dialog.getByLabel('Room name').fill('Reading group');
        await dialog.getByLabel('Atlas fixture',{exact:true}).check();
        await dialog.getByLabel('Room role for Atlas fixture').fill('Reader');
        await dialog.getByLabel('Finch fixture',{exact:true}).check();
        await dialog.getByLabel('Room role for Finch fixture').fill('Challenger');
        await dialog.getByLabel('Rounds',{exact:true}).fill('2');
        await dialog.getByRole('button',{name:'Create room'}).click();
        await page.getByRole('heading',{name:'Reading group'}).waitFor();
        await page.getByRole('button',{name:'Start',exact:true}).click();
        await page.getByRole('button',{name:'Pause',exact:true}).waitFor();
        await page.getByRole('button',{name:'Cancel',exact:true}).click();
        await page.locator('#room-state').getByText('Cancelled',{exact:true}).waitFor();
        assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
        assert.equal(await page.getByLabel('Room navigation').isVisible(),true);
        assert.deepEqual(errors,[]);assert.deepEqual(external,[]);
        console.log('PASS synthetic operator creation, direct message, XSS text, state controls, results and viewport at '+width+'px');
      } finally {await page.close();await instance.close();}
    }
  } finally {await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
