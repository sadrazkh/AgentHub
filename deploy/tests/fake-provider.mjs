// Stands in for the model services in e2e.sh: answers every model call with a fixed reply and fixed token counts.
import http from 'node:http'

const text = (s) => ({ type: 'text', text: s })
function sse(res, events) {
  res.writeHead(200, { 'content-type': 'text/event-stream' })
  for (const [name, data] of events) res.write(`${name ? `event: ${name}\n` : ''}data: ${JSON.stringify(data)}\n\n`)
  res.end()
}
const json = (res, status, data) => { res.writeHead(status, { 'content-type': 'application/json' }); res.end(JSON.stringify(data)) }

function anthropic(res, body) {
  const message = { id: 'msg_1', type: 'message', role: 'assistant', model: body.model, content: [], stop_reason: null, stop_sequence: null, usage: { input_tokens: 100, output_tokens: 1, cache_read_input_tokens: 1000, cache_creation_input_tokens: 200 } }
  if (!body.stream) return json(res, 200, { ...message, content: [text('PONG-CLAUDE')], stop_reason: 'end_turn', usage: { ...message.usage, output_tokens: 7 } })
  sse(res, [
    { type: 'message_start', message },
    { type: 'content_block_start', index: 0, content_block: text('') },
    { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: 'PONG-CLAUDE' } },
    { type: 'content_block_stop', index: 0 },
    { type: 'message_delta', delta: { stop_reason: 'end_turn', stop_sequence: null }, usage: { output_tokens: 7 } },
    { type: 'message_stop' },
  ].map((e) => [e.type, e]))
}

function openai(res, body) {
  const item = { id: 'm1', type: 'message', status: 'completed', role: 'assistant', content: [{ type: 'output_text', text: 'PONG-CODEX', annotations: [] }] }
  const response = { id: 'resp_1', object: 'response', model: body.model, output: [] }
  const usage = { input_tokens: 500, input_tokens_details: { cached_tokens: 300 }, output_tokens: 9, output_tokens_details: { reasoning_tokens: 2 }, total_tokens: 509 }
  sse(res, [
    { type: 'response.created', response: { ...response, status: 'in_progress' } },
    { type: 'response.output_item.added', output_index: 0, item: { ...item, content: [] } },
    { type: 'response.output_text.delta', item_id: 'm1', output_index: 0, content_index: 0, delta: 'PONG-CODEX' },
    { type: 'response.output_item.done', output_index: 0, item },
    { type: 'response.completed', response: { ...response, status: 'completed', output: [item], usage } },
  ].map((e) => [e.type, e]))
}

function gemini(res, stream) {
  const reply = { candidates: [{ content: { role: 'model', parts: [{ text: 'PONG-GEMINI' }] }, finishReason: 'STOP', index: 0 }], usageMetadata: { promptTokenCount: 50, candidatesTokenCount: 5, totalTokenCount: 55 } }
  if (stream) sse(res, [[null, reply]])
  else json(res, 200, reply)
}

http.createServer((req, res) => {
  const chunks = []
  req.on('data', (c) => chunks.push(c)).on('end', () => {
    // Only the keys stored in the hub may arrive here, never a workspace's own key.
    const credentials = [req.headers['x-api-key'], req.headers['x-goog-api-key'], req.headers.authorization].filter(Boolean)
    if (!credentials.length || credentials.some((c) => !c.includes('provider-secret'))) return json(res, 401, { error: { message: 'wrong key' } })
    let body = {}
    try { body = JSON.parse(Buffer.concat(chunks).toString() || '{}') } catch { /* not JSON */ }
    if (req.url.includes('count_tokens')) return json(res, 200, { input_tokens: 10 })
    if (req.url.includes('/v1/messages')) return anthropic(res, body)
    if (req.url.includes('/responses')) return openai(res, body)
    if (req.url.includes('enerateContent')) return gemini(res, req.url.includes(':stream'))
    json(res, 404, {})
  })
}).listen(8080)
