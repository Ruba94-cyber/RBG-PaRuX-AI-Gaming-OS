import { parseArgs } from 'node:util';
import { makeExtractor } from './worker.mjs';

const { values } = parseArgs({ options: { files: { type: 'string', default: '5000' } } });
if (!/^[1-9][0-9]{0,4}$/.test(values.files) || Number(values.files) > 50_000)
    throw new Error('Use --files with an integer from 1 to 50000');
const files = Number(values.files);
const extensions = ['.ts', '.tsx', '.mts', '.cts'];
const initialized = performance.now();
const extract = await makeExtractor();
const initializationMs = performance.now() - initialized;

function declarationSet(index) {
    const extension = extensions[index % extensions.length];
    const lines = [
        'export interface Shape' + index + ' { height: number; }',
        'export type Value' + index + ' = Shape' + index + ' & { visible: true };',
        'export class Paint' + index + ' implements Shape' + index +
            ' { height = 1; render(): number { return this.height; } }',
        'export const make' + index + ' = (): Paint' + index + ' => new Paint' + index + '();',
    ];
    if (extension === '.tsx') lines.push('export const view' + index + ' = () => <div />;');
    const result = extract(lines.join('\n'), extension);
    const expected = extension === '.tsx' ? 8 : 7;
    if (result.status !== 'ok' || result.declarations.length !== expected ||
        result.declarations[0].name !== 'Shape' + index)
        throw new Error('Synthetic declaration set did not verify');
    return expected;
}

for (let index = 0; index < 256; index++) declarationSet(index);
const started = performance.now();
let declarations = 0;
for (let index = 0; index < files; index++) declarations += declarationSet(index);
const elapsedMs = performance.now() - started;

// Single-process, warmed syntax only: no disk scan, IPC, graph, hardware
// acceleration, runtime comparison or semantic/type-checking claim.
process.stdout.write(JSON.stringify({
    scope: 'synthetic-typescript-syntax-only',
    epoch: 1,
    node: process.version,
    platform: process.platform,
    arch: process.arch,
    files,
    declarations,
    initializationMs,
    elapsedMs,
    peakProcessRssBytes: process.resourceUsage().maxRSS * 1024
}) + '\n');
