import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { test } from 'node:test'
import { enumerate, pageSizes } from '../src/aclEnumeration.ts'

const origin = 'https://example.azure-api.net'
const rows = Array.from({ length: 10 }, (_, i) => ({
  id: String(i).padStart(64, '0'), fileName: `file${i % 3}.pdf`, pageNumber: i + 1,
}))
const digest = createHash('sha256').update(rows.map(r => `${r.id}\t${r.fileName}\t${r.pageNumber}`).join('\n')).digest('hex')

function run(size, change = () => {}, prefix = 'acl') {
  return enumerate({ origin, prefix }, 'test', size, new AbortController().signal, () => {}, async (url, init) => {
    assert.equal(url.pathname, `/${prefix}docs-knowledge/datasets/default/tables/${prefix}docs/items`)
    assert.equal(init.redirect, 'error')
    const skip = Number(url.searchParams.get('$skip'))
    const body = { value: rows.slice(skip, skip + size) }
    if (body.value.length === size) {
      url.searchParams.set('$skip', String(skip + size))
      body['@odata.nextLink'] = url.href
    }

    return change(body, skip) ?? Response.json(body, { headers: { 'X-ACL-Baseline': `admin:10:${digest}` } })
  })
}

test('existing deployment uses its own route, baseline header and reported index', async () => {
  const report = await run(25, body => Response.json(body, {
    headers: { 'X-DEV-Baseline': `admin:10:${digest}` },
  }), 'dev')
  assert.equal(report.index, 'devdocs')
  assert.equal(report.passed, true)
  await assert.rejects(run(25, undefined, '../'), /Invalid validation/)
})

test('all page sizes yield identical sanitized evidence, including empty terminal pages', async () => {
  for (const size of pageSizes) {
    const report = await run(size)
    assert.equal(report.passed, true)
    assert.equal(report.pages, Math.floor(10 / size) + 1)
    assert.equal(report.digest, digest)
    assert.doesNotMatch(JSON.stringify(report), /fileName|\.pdf|Bearer/)
  }
})

test('refuses missing, repeated, foreign and malformed continuations', async () => {
  for (const next of [undefined, 'not a URL', null, 'https://example.org/']) {
    await assert.rejects(run(5, body => { body['@odata.nextLink'] = next }), /continuation/)
  }
  await assert.rejects(run(5, body => {
    body['@odata.nextLink'] = body['@odata.nextLink'].replace('skip=5', 'skip=0')
  }), /continuation/)
})

test('HTTP failures, duplicate ids, unexpected content and missing baselines cannot pass', async () => {
  await assert.rejects(run(5, (_, skip) => skip ? new Response(null, { status: 403 }) : undefined), /HTTP 403/)
  await assert.rejects(run(5, body => { body.value[1] = rows[0] }), /Duplicate/)
  await assert.rejects(run(5, body => { body.value[0] = { ...rows[0], content: 'unexpected' } }), /fields/)
  await assert.rejects(run(5, body => Response.json(body)), /baseline/)
})

test('fails for truncated results or a substituted private PDF even with three distinct sources', async () => {
  assert.equal((await run(25, body => { body.value.pop() })).passed, false)
  const report = await run(25, body => {
    body.value = body.value.map(r => r.fileName === 'file0.pdf' ? { ...r, fileName: 'other.pdf' } : r)
  })
  assert.equal(report.sources, 3)
  assert.equal(report.passed, false)
})
