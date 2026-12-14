export const pageSizes = [1, 5, 10, 25, 100]

export async function enumerate({ origin, prefix }: { origin: string; prefix: string }, token: string, pageSize: number, signal: AbortSignal,
  progress: (pages: number, chunks: number) => void, request = fetch) {
  if (!pageSizes.includes(pageSize) || !token || !/^[a-z]{3}$/.test(prefix) || !/^https:\/\/[a-z0-9-]+\.azure-api\.net$/.test(origin))
    throw new Error('Invalid validation settings or missing sign-in.')
  const index = `${prefix}docs`
  const path = `/${index}-knowledge/datasets/default/tables/${index}/items`
  const rows: string[] = []
  const files = new Set<string>()
  let previous = ''
  let pages = 0
  let baseline: string | undefined
  let next: unknown
  for (;;) {
    const url = new URL(path, origin)
    url.search = new URLSearchParams({
      $top: String(pageSize), $skip: String(rows.length), $select: 'id,fileName,pageNumber', $orderby: 'id asc',
    }).toString()
    // Validate the server continuation, but only send credentials to a locally constructed URL.
    if (pages) {
      const link = typeof next === 'string' && URL.canParse(next) ? new URL(next) : null
      if (!link || link.origin !== origin || link.pathname !== path || link.username || link.password || link.hash ||
        link.searchParams.size !== 4 || [...url.searchParams].some(([key, value]) => link.searchParams.get(key) !== value))
        throw new Error('Invalid page continuation.')
    }
    const response = await request(url, {
      headers: { Authorization: `Bearer ${token}` }, redirect: 'error', credentials: 'omit', cache: 'no-store', signal,
    })
    if (response.status !== 200) throw new Error(`APIM returned HTTP ${response.status}. Check tester access and sign in again.`)
    const header = response.headers.get(`X-${prefix.toUpperCase()}-Baseline`)
    if (!header || !/^(admin|rmeure):[1-9]\d{0,3}:[a-f0-9]{64}$/.test(header) || (baseline && header !== baseline))
      throw new Error('Missing or changed ACL baseline.')
    baseline = header
    const [tester, count, expectedDigest] = header.split(':')
    const expected = Number(count)
    const body: unknown = await response.json()
    if (!body || typeof body !== 'object' || !('value' in body) || !Array.isArray(body.value) ||
      body.value.length > pageSize || Object.keys(body).some(key => !['value', '@odata.nextLink'].includes(key)))
      throw new Error('Invalid metadata page.')
    for (const row of body.value) {
      if (!row || typeof row.id !== 'string' || !/^[a-f0-9]{64}$/.test(row.id) ||
        typeof row.fileName !== 'string' || !row.fileName || /[\r\n\t]/.test(row.fileName) ||
        !Number.isSafeInteger(row.pageNumber) || row.pageNumber < 1 || Object.keys(row).length !== 3)
        throw new Error('Unexpected metadata fields.')
      if (row.id <= previous) throw new Error('Duplicate or out-of-order chunk.')
      previous = row.id
      rows.push(`${row.id}\t${row.fileName}\t${row.pageNumber}`)
      files.add(row.fileName)
    }
    progress(++pages, rows.length)
    if (rows.length > expected) throw new Error('More chunks than the approved baseline.')
    if (body.value.length === pageSize) {
      if (!('@odata.nextLink' in body)) throw new Error('Missing page continuation.')
      next = body['@odata.nextLink']
      continue
    }
    if ('@odata.nextLink' in body) throw new Error('Unexpected page continuation.')
    const hash = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(rows.join('\n')))
    const digest = Array.from(new Uint8Array(hash), byte => byte.toString(16).padStart(2, '0')).join('')
    return {
      index, tester, checkedAt: new Date().toISOString(), pageSize, pages,
      chunks: rows.length, expected, sources: files.size, digest, expectedDigest,
      passed: rows.length === expected && files.size === 3 && digest === expectedDigest,
    }
  }
}
