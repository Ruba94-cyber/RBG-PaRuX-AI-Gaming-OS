import http from 'node:http';
import { Readable, Transform } from 'node:stream';
import { parseArgs } from 'node:util';
import { Ollama } from 'ollama';

const sdk = 'ollama-js@0.6.4';
const model = 'parux-main';
const prompt = 'Reply in one sentence about the color blue.';
const limitBytes = 2 * 1024 * 1024;
const endpoints = new Map([
    ['/api/parux/capabilities', 'GET'],
    ['/api/tags', 'GET'],
    ['/api/ps', 'GET'],
    ['/api/show', 'POST'],
    ['/api/chat', 'POST'],
    ['/api/generate', 'POST'],
    ['/api/v1/conversations', 'GET'],
]);

function numericLoopback(value) {
    if (typeof value !== 'string' || !/^http:\/\/(?:127\.0\.0\.1|\[::1\]):[1-9][0-9]{0,4}\/?$/.test(value) || /\s/.test(value))
        throw new Error('Invalid loopback address');
    const url = new URL(value);
    if (!url.port) throw new Error('Explicit non-default port required');
    return url.origin;
}

// An explicit direct agent, no redirects, no use of proxy or SDK account settings.
// Every call has a path, method, byte and time limit, including response consumption.
function directFetch(origin, agent, input, init = {}) {
    const url = new URL(input);
    const method = init.method ?? 'GET';
    if (origin !== url.origin || url.username || url.password || url.search || url.hash
        || endpoints.get(url.pathname) !== method)
        throw new Error('Unexpected SDK request');
    const timeout = AbortSignal.timeout(method === 'POST' && url.pathname !== '/api/show' ? 60_000 : 10_000);
    const signal = init.signal ? AbortSignal.any([timeout, init.signal]) : timeout;
    return new Promise((resolve, reject) => {
        const headers = Object.fromEntries(new Headers(init.headers));
        const request = http.request(url, { method, headers, agent, signal }, response => {
            if (response.statusCode < 200 || (response.statusCode >= 300 && response.statusCode < 400)) {
                response.destroy();
                reject(new Error('Unexpected HTTP status'));
                return;
            }
            let bytes = 0;
            const bounded = new Transform({
                transform(chunk, _encoding, callback) {
                    bytes += chunk.length;
                    if (bytes > limitBytes) {
                        response.destroy();
                        callback(new Error('Response limit exceeded'));
                    } else callback(null, chunk);
                }
            });
            const stop = () => bounded.destroy(signal.reason);
            signal.addEventListener('abort', stop, { once: true });
            response.on('error', error => bounded.destroy(signal.aborted ? signal.reason : error));
            // Returning from iteration or aborting must close the owned response.
            bounded.on('close', () => {
                signal.removeEventListener('abort', stop);
                response.destroy();
            });
            if (signal.aborted) stop();
            else response.pipe(bounded);
            const status = response.statusCode;
            if (status === 204 || status === 205) {
                bounded.resume();
                resolve(new Response(null, { status }));
            } else {
                const type = response.headers['content-type'];
                resolve(new Response(Readable.toWeb(bounded), { status, headers: type ? { 'Content-Type': type } : {} }));
            }
        });
        request.on('error', reject);
        request.end(init.body);
    });
}

async function expectStatus(work, ...statuses) {
    try { await work(); }
    catch (error) {
        if (statuses.includes(error.status_code)) return;
        throw error;
    }
    throw new Error('Unexpected success');
}

function requireLiveFrame(frame) {
    // The logical model alias is a wire receipt, not proof of loaded weights.
    if (frame?.model !== model || typeof frame.done !== 'boolean')
        throw new Error('Unexpected SDK model alias or lifecycle');
}

function requireTextCompletion(frame) {
    // Older bridges omit the reason; a token cap still completes the turn.
    if (frame.done !== true || (frame.done_reason != null && !['stop', 'length'].includes(frame.done_reason)))
        throw new Error('Unsuccessful SDK text completion');
}

function assistantContent(frame) {
    if (frame.message?.role !== 'assistant' || typeof frame.message.content !== 'string')
        throw new Error('Invalid SDK assistant message');
    return frame.message.content;
}

async function main() {
    const { values } = parseArgs({ options: { host: { type: 'string' }, 'live-chat': { type: 'boolean' } } });
    const origin = numericLoopback(values.host);
    const token = process.env.PARUX_OLLAMA_ACCEPTANCE_BEARER ?? '';
    if (token.length !== 52 || !/^parux-sk-[A-Za-z0-9_-]{43}$/.test(token))
        throw new Error('Provider-only key required');
    const agent = new http.Agent({ keepAlive: false });
    const fetch = directFetch.bind(null, origin, agent);
    const headers = { Authorization: 'Bearer ' + token };
    const cases = [];
    async function check(name, work) {
        try {
            await work();
            cases.push({ check: name, status: 'PASS' });
        } catch {
            cases.push({ check: name, status: 'FAIL' });
        }
    }
    try {
        const response = await fetch(origin + '/api/parux/capabilities', { headers });
        const identity = await response.json();
        if (!response.ok || identity?.implementation !== 'PaRuX' || identity.protocol !== 'ollama-compatible'
            || !Number.isSafeInteger(identity.schema_version) || identity.schema_version < 1)
            throw new Error('PaRuX identity unavailable');
        const client = new Ollama({ host: origin, fetch, headers });
        await check('list_models', async () => {
            if (!Array.isArray((await client.list()).models)) throw new Error('Invalid catalog');
        });
        await check('running_models', async () => {
            if (!Array.isArray((await client.ps()).models)) throw new Error('Invalid process list');
        });
        await check('show_completion_model', async () => {
            const caps = (await client.show({ model })).capabilities;
            if (!Array.isArray(caps) || !caps.includes('completion')) throw new Error('No completion capability');
        });
        await check('whitespace_model', () => expectStatus(() => client.show({ model: ' ' }), 400));
        await check('unknown_model', () => expectStatus(() => client.show({ model: 'parux-test-absent-model' }), 404));
        await check('owner_scope_rejected', async () => {
            const denied = await fetch(origin + '/api/v1/conversations', { headers });
            await denied.body?.cancel();
            if (![401, 403].includes(denied.status)) throw new Error('Scope was not enforced');
        });
        if (values['live-chat'] && cases.every(row => row.status === 'PASS')) {
            await check('buffered_chat', async () => {
                const frame = await client.chat({ model, stream: false, options: { num_predict: 32 },
                    messages: [{ role: 'user', content: prompt }] });
                requireLiveFrame(frame);
                requireTextCompletion(frame);
                if (!assistantContent(frame).trim()) throw new Error('No buffered assistant text');
            });
            await check('complete_stream', async () => {
                const stream = await client.generate({ model, prompt, stream: true, options: { num_predict: 32 } });
                let done = false;
                let text = false;
                let count = 0;
                try {
                    for await (const chunk of stream) {
                        if (done || ++count > 128) throw new Error('Invalid stream framing');
                        requireLiveFrame(chunk);
                        if (typeof chunk.response !== 'string') throw new Error('Invalid SDK generated text');
                        text ||= chunk.response.trim().length > 0;
                        done = chunk.done;
                        if (done) requireTextCompletion(chunk);
                    }
                    if (!done || !text) throw new Error('Stream did not complete');
                } finally { client.abort(); }
            });
            await check('client_cancels_stream', async () => {
                const stream = await client.chat({ model, stream: true, options: { num_predict: 32 },
                    messages: [{ role: 'user', content: prompt }] });
                const iterator = stream[Symbol.asyncIterator]();
                let requestedAbort = false;
                try {
                    for (let count = 0; count < 128; count++) {
                        const next = await iterator.next();
                        if (next.done) break;
                        requireLiveFrame(next.value);
                        if (next.value.done) break;
                        if (!requestedAbort && assistantContent(next.value).trim()) {
                            requestedAbort = true;
                            client.abort();
                        }
                    }
                } catch (error) {
                    if (requestedAbort && error?.name === 'AbortError') return;
                    throw error;
                } finally {
                    client.abort();
                    await iterator.return?.();
                }
                throw new Error('No SDK abort observed');
            });
        } else {
            const status = values['live-chat'] ? 'BLOCKED' : 'NOT RUN';
            cases.push({ check: 'buffered_chat', status }, { check: 'complete_stream', status },
                { check: 'client_cancels_stream', status });
        }
        report({ sdk, checks: cases });
        return cases.some(row => row.status === 'FAIL' || row.status === 'BLOCKED') ? 1 : 0;
    } finally { agent.destroy(); }
}

function report(value) { process.stdout.write(JSON.stringify(value) + '\n'); }

// The upstream SDK may print text while parsing an error response. Keep
// stdout machine-readable and never print SDK errors or response payloads.
const { log, warn, error } = console;
try {
    console.log = console.warn = console.error = () => {};
    process.exitCode = await main();
} catch {
    report({ sdk, status: 'BLOCKED', reason: 'acceptance_prerequisites_or_identity' });
    process.exitCode = 2;
} finally {
    Object.assign(console, { log, warn, error });
}
