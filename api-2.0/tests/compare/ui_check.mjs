// Opens every page of the web app against one API and records what the browser saw:
// API calls that failed (status >= 400), console errors, and the visible text of each page.
// Run it once per API (each serving web/dist), then compare the two JSON files:
//   node ui_check.mjs http://localhost:5080 old.json
//   node ui_check.mjs http://localhost:5081 new.json
//   node ui_check.mjs --compare old.json new.json
import { chromium } from 'playwright'
import fs from 'node:fs'

if (process.argv[2] === '--compare') {
  const a = JSON.parse(fs.readFileSync(process.argv[3], 'utf8')), b = JSON.parse(fs.readFileSync(process.argv[4], 'utf8'))
  let bad = 0
  for (const page of Object.keys(a.pages)) {
    const pa = a.pages[page], pb = b.pages[page]
    if (!pb) { console.log('missing in B:', page); bad++; continue }
    const same = pa.text === pb.text && JSON.stringify(pa.failed) === JSON.stringify(pb.failed) && pa.errors.length === pb.errors.length
    console.log(`${same ? 'same' : 'DIFF'}  ${page}  (${pa.calls} API calls, ${pa.failed.length} failed, ${pa.errors.length} console errors)`)
    if (!same) {
      bad++
      if (pa.text !== pb.text) {
        const la = pa.text.split('\n'), lb = pb.text.split('\n')
        const i = la.findIndex((l, k) => l !== lb[k])
        console.log('   text A:', la[i], '\n   text B:', lb[i])
      }
      if (JSON.stringify(pa.failed) !== JSON.stringify(pb.failed)) console.log('   failed A:', pa.failed, '\n   failed B:', pb.failed)
    }
  }
  console.log(bad ? `${bad} pages differ` : 'all pages look the same')
  process.exit(bad ? 1 : 0)
}

const base = process.argv[2] ?? 'http://localhost:5080'
const out = process.argv[3] ?? 'ui.json'
const browser = await chromium.launch()
const ctx = await browser.newContext({ viewport: { width: 1500, height: 950 } })
const page = await ctx.newPage()
let calls = 0, failed = [], errors = []
page.on('response', r => {
  const u = new URL(r.url())
  if (!u.pathname.startsWith('/api/')) return
  calls++
  if (r.status() >= 400) failed.push(`${r.request().method()} ${u.pathname} ${r.status()}`)
})
page.on('console', m => { if (m.type() === 'error') errors.push(m.text().slice(0, 200)) })
page.on('pageerror', e => errors.push(String(e).slice(0, 200)))

await page.goto(base + '/signin')
await page.fill('input[type=email]', 'mia.diaz@northshore.example')
await page.fill('input[type=password]', 'Demo@123')
await page.keyboard.press('Enter')
await page.waitForURL(/\/projects/, { timeout: 15000 })

const result = { base, pages: {} }
const visit = async (name, path) => {
  calls = 0; failed = []; errors = []
  await page.goto(base + path)
  await page.waitForLoadState('networkidle').catch(() => {})
  await page.waitForTimeout(600)
  const text = (await page.locator('main, #root').first().innerText().catch(() => ''))
    .replace(/\d{1,2}:\d{2}(:\d{2})?\s?(AM|PM)?/gi, '<time>')
    .replace(/\b(just now|\d+ (seconds?|minutes?|hours?) ago)\b/gi, '<ago>')
  result.pages[name] = { calls, failed: [...failed].sort(), errors: [...errors], text }
  console.log(`${name.padEnd(28)} ${calls} API calls, ${failed.length} failed, ${errors.length} console errors`)
}

await visit('portfolio', '/projects')
for (const p of ['profile', 'crew-plan', 'precon-services', 'overheads', 'bid-board', 'scope-match', 'base-requirements',
                 'price-roll-up', 'alternates', 'allowances', 'unit-prices'])
  await visit('EST-24031 ' + p, `/p/EST-24031/v/2/${p}`)
for (const s of ['', 'users', 'partners', 'staff', 'templates', 'audit']) await visit('admin ' + (s || 'home'), '/admin/' + s)
await visit('account', '/account')
fs.writeFileSync(out, JSON.stringify(result, null, 1))
await browser.close()
