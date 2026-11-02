// The app's side of the Revit bridge: copy this one file into the app. No dependencies.
//
//   const revit = new RevitBridge()
//   revit.on('selectionChanged', ({ ids }) => highlight(ids))
//   revit.on('geometry', (e) => addLayers(e.layers))
//   revit.handle('runCommand', ({ id }) => runCommand(id))   // lets an AI client drive the app, via app_call
//   revit.connect()
//   const { layers, nextOffset } = await revit.call('export_geometry', { category: 'Walls' })
//   await revit.call('select_elements', { ids: [123], zoom: true })
//
// Geometry is metres, z up, in Revit's internal coordinates unless shared are asked for; for three.js write (x, y, z) as
// (x, z, -y), as scripts/upload-reference.mjs does. layer.elements maps index runs to element ids.

export type RevitEvent = 'selectionChanged' | 'viewActivated' | 'documentChanged' | 'geometry' | 'connected' | 'disconnected'
type Listener = (data: any) => void
type Handler = (args: any) => unknown

const RETRY_MS = 10000

export class RevitBridge {
  url: string
  socket: WebSocket | null = null
  private wanted = false
  private nextId = 1
  private pending = new Map<number, { resolve: (v: any) => void; reject: (e: Error) => void }>()
  private listeners = new Map<string, Set<Listener>>()
  private handlers = new Map<string, Handler>()

  constructor(url = 'ws://localhost:48884/bridge') {
    this.url = url
    this.handle('methods', () => [...this.handlers.keys()])
  }

  get connected() {
    return this.socket?.readyState === WebSocket.OPEN
  }

  /** Connects, and keeps reconnecting while Revit is closed or restarting, until close(). */
  connect() {
    this.wanted = true
    this.open()
  }

  close() {
    this.wanted = false
    this.socket?.close()
  }

  /** Calls a Revit tool; rejects if not connected or if Revit reports an error. */
  call<T = any>(tool: string, args: Record<string, unknown> = {}): Promise<T> {
    if (!this.socket || !this.connected) return Promise.reject(new Error('Revit is not connected.'))
    const id = this.nextId++
    const socket = this.socket
    return new Promise<T>((resolve, reject) => {
      this.pending.set(id, { resolve, reject })
      socket.send(JSON.stringify({ id, tool, args }))
    })
  }

  /** Listens for a Revit event; returns the unsubscribe. */
  on(event: RevitEvent, listener: Listener) {
    const set = this.listeners.get(event) ?? new Set<Listener>()
    this.listeners.set(event, set)
    set.add(listener)
    return () => set.delete(listener)
  }

  /** Offers a method to Revit's app_call tool. */
  handle(method: string, handler: Handler) {
    this.handlers.set(method, handler)
  }

  private emit(event: string, data?: unknown) {
    this.listeners.get(event)?.forEach((l) => l(data))
  }

  private open() {
    const socket = new WebSocket(this.url)
    this.socket = socket
    socket.onopen = () => this.emit('connected')
    socket.onmessage = (m) => void this.receive(socket, JSON.parse(m.data))
    socket.onclose = () => {
      for (const p of this.pending.values()) p.reject(new Error('Revit disconnected.'))
      this.pending.clear()
      this.emit('disconnected')
      if (this.wanted) setTimeout(() => this.wanted && this.open(), RETRY_MS)
    }
  }

  private async receive(socket: WebSocket, m: any) {
    if (m.event) return this.emit(m.event, m.data)
    if (m.callId) {
      const handler = this.handlers.get(m.method)
      try {
        if (!handler) throw new Error(`The app has no method '${m.method}'.`)
        socket.send(JSON.stringify({ replyTo: m.callId, result: (await handler(m.args)) ?? null }))
      } catch (e) {
        socket.send(JSON.stringify({ replyTo: m.callId, error: e instanceof Error ? e.message : String(e) }))
      }
      return
    }
    const pending = this.pending.get(m.id)
    if (!pending) return
    this.pending.delete(m.id)
    if ('error' in m) pending.reject(new Error(m.error))
    else pending.resolve(m.result)
  }
}
