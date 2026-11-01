// Checks the whole path against a running Revit with a model open: an AI client over MCP on one side,
// the app's own client (client/revitBridge.ts) on the other. Read-only, apart from the selection.
// Usage: node scripts/e2e.ts [port]   (default 48884)
import { RevitBridge } from '../client/revitBridge.ts'

const port = process.argv[2] ?? '48884'
let failures = 0
function check(name: string, ok: boolean, detail: unknown = '') {
  if (!ok) failures++
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${name} ${detail === '' ? '' : JSON.stringify(detail)}`)
}

let rpcId = 1
async function mcp(method: string, params: unknown = {}) {
  const res = await fetch(`http://localhost:${port}/mcp`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream' },
    body: JSON.stringify({ jsonrpc: '2.0', id: rpcId++, method, params }),
  })
  return (await res.json()) as any
}
async function tool(name: string, args: unknown = {}) {
  const r = await mcp('tools/call', { name, arguments: args })
  const text = r.result?.content?.[0]?.text
  if (r.error || r.result?.isError) throw new Error(`${name}: ${r.error?.message ?? text}`)
  return JSON.parse(text)
}
const next = <T>(bridge: RevitBridge, event: any, ms = 15000) =>
  new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`No ${event} event in ${ms} ms`)), ms)
    const off = bridge.on(event, (d) => {
      clearTimeout(timer)
      off()
      resolve(d)
    })
  })

// MCP side.
const init = await mcp('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'e2e', version: '1' } })
check('initialize', init.result?.protocolVersion === '2025-06-18', init.result?.serverInfo)
const names: string[] = (await mcp('tools/list')).result.tools.map((t: any) => t.name)
check('tools listed', names.includes('revit_status'), names)
check('raw geometry is not offered to AI', !names.includes('export_geometry'))
const writes = names.includes('set_parameter')
console.log(`     writes are ${writes ? 'ON: this run changes a Comments value in the open model' : 'off, the default'}`)

const t0 = performance.now()
const status = await tool('revit_status')
check(`revit_status answers on Revit's thread (${(performance.now() - t0).toFixed(0)} ms)`, !!status.document, status)

const near = (a: number[], b: number[]) => a.every((v, i) => Math.abs(v - b[i]) < 0.01)
const { surveyPoint: sp, projectBasePoint: pb } = status.coordinates
check('shared transform matches the survey point', near(sp.transformedMetres, sp.sharedMetres), sp)
check('shared transform matches the project base point', near(pb.transformedMetres, pb.sharedMetres), pb)

const categories = await tool('list_categories')
check('list_categories', categories.length > 0, categories.slice(0, 5))
const walls = await tool('query_elements', { category: 'Walls', limit: 5 })
check('query_elements', walls.elements.length > 0, { total: walls.total, first: walls.elements[0] })
const wall = await tool('get_element', { id: walls.elements[0].id })
check('get_element', wall.parameters.length > 0, { parameters: wall.parameters.length, box: wall.boundingBoxMetres })

// The app's side.
const app = new RevitBridge(`ws://localhost:${port}/bridge`)
const connected = next(app, 'connected')
app.handle('ping', (args) => ({ pong: args }))
app.connect()
await connected
check('the app connects', true)

// Selection, both ways: the app selects, and Revit pushes the change back.
const pushed = next<any>(app, 'selectionChanged')
const selected = await app.call('select_elements', { ids: [walls.elements[0].id] })
check('the app selects in Revit', selected.selected === 1, selected)
const event = await pushed
check('Revit pushes the selection to the app', event.ids[0] === walls.elements[0].id, event)
check('get_selection agrees', (await tool('get_selection'))[0].id === walls.elements[0].id)
await app.call('select_elements', { ids: [] })

// Geometry directly to the app.
const t1 = performance.now()
const geometry = await app.call('export_geometry', { category: 'Walls', limit: 50 })
const layer = geometry.layers[0]
const triangles = layer.indices.length / 3
check(`export_geometry (${(performance.now() - t1).toFixed(0)} ms)`, triangles > 0, { layer: layer.name, objects: layer.objects, triangles, nextOffset: geometry.nextOffset })
const vertices = layer.positions.length / 3
check('every index names a vertex', layer.indices.every((i: number) => i >= 0 && i < vertices))
const lastRange = layer.elements.at(-1)
check('element ranges cover the indices', lastRange.firstIndex + lastRange.indexCount === layer.indices.length)
check('every element range is whole triangles', layer.elements.every((e: any) => e.indexCount % 3 === 0))

// Winding: a closed solid wound outward has a positive signed volume.
let outward = 0
for (const e of layer.elements) {
  const first = layer.indices[e.firstIndex]
  const p = (i: number) => [layer.positions[i * 3], layer.positions[i * 3 + 1], layer.positions[i * 3 + 2]].map((v, k) => v - layer.positions[first * 3 + k])
  let volume = 0
  for (let k = e.firstIndex; k < e.firstIndex + e.indexCount; k += 3) {
    const [a, b, c] = [p(layer.indices[k]), p(layer.indices[k + 1]), p(layer.indices[k + 2])]
    volume += a[0] * (b[1] * c[2] - b[2] * c[1]) - a[1] * (b[0] * c[2] - b[2] * c[0]) + a[2] * (b[0] * c[1] - b[1] * c[0])
  }
  if (volume > 0) outward++
}
check('triangles wind outward', outward === layer.elements.length, { outward, of: layer.elements.length })

const box = (positions: number[], axis: number) => {
  let lo = Infinity
  let hi = -Infinity
  for (let i = axis; i < positions.length; i += 3) {
    lo = Math.min(lo, positions[i])
    hi = Math.max(hi, positions[i])
  }
  return [lo, hi]
}
console.log('     extent in metres', { x: box(layer.positions, 0), y: box(layer.positions, 1), z: box(layer.positions, 2) })

// An AI client sends geometry to the app; only a summary comes back to it.
const arriving = next<any>(app, 'geometry')
const sent = await tool('send_geometry_to_app', { category: 'Walls', limit: 5 })
const received = await arriving
check('send_geometry_to_app reaches the app', received.layers[0].positions.length > 0, sent)
check('the AI gets only a summary', !JSON.stringify(sent).includes('positions'))

// An AI client calls into the app.
const answer = await tool('app_call', { method: 'ping', args: { n: 1 } })
check('app_call reaches the app and returns', answer.pong?.n === 1, answer)
check('app_call can list what the app offers', (await tool('app_call', { method: 'methods' })).includes('ping'))

// A whole category, paged as the app would.
const t2 = performance.now()
let elements = 0
let wholeTriangles = 0
let bytes = 0
for (let offset: number | null = 0; offset !== null; ) {
  const page: any = await app.call('export_geometry', { category: 'Walls', offset, limit: 500 })
  bytes += JSON.stringify(page).length
  for (const l of page.layers) {
    elements += l.objects
    wholeTriangles += l.indices.length / 3
  }
  offset = page.nextOffset
}
check(`a whole category pages to its end (${(performance.now() - t2).toFixed(0)} ms)`, elements > 0 && elements <= walls.total, { elements, of: walls.total, triangles: wholeTriangles, megabytes: +(bytes / 1e6).toFixed(1) })

if (writes) {
  const changed = next<any>(app, 'documentChanged')
  const value = `e2e ${Date.now()}`
  const result = await tool('set_parameter', { id: walls.elements[0].id, parameter: 'Comments', value })
  check('set_parameter changes the value', result.value === value, result)
  check('Revit pushes the change to the app', (await changed).modified.includes(walls.elements[0].id))
  const read = await tool('get_element', { id: walls.elements[0].id })
  check('the change reads back', read.parameters.find((p: any) => p.name === 'Comments')?.value === value)
  const refused = await mcp('tools/call', { name: 'set_parameter', arguments: { id: walls.elements[0].id, parameter: 'No Such Parameter', value: 'x' } })
  check('an unknown parameter is an error, not a crash', refused.result?.isError === true, refused.result?.content?.[0]?.text)
}

// A page from elsewhere is refused.
const refused = await fetch(`http://localhost:${port}/mcp`, { method: 'POST', headers: { Origin: 'https://evil.example', 'Content-Type': 'application/json' }, body: '{}' })
check('other origins are refused', refused.status === 403, refused.status)

app.close()
console.log(failures ? `\n${failures} FAILED` : '\nAll passed')
process.exit(failures ? 1 : 0)
