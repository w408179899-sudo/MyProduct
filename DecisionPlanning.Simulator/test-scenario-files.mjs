// CLI integration check. Usage: node DecisionPlanning.Simulator/test-scenario-files.mjs [artifacts-directory]
import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const project = dirname(fileURLToPath(import.meta.url))
const output = resolve(process.argv[2] ?? join(project, '../.artifacts/decision-scenario-files'))
mkdirSync(output, { recursive: true })
const root = mkdtempSync(join(output, 'scenarios-'))
const build = join(root, 'build')
const compiled = spawnSync('dotnet', ['build', join(project, 'DecisionPlanning.Simulator.csproj'),
    '-c', 'Release', '--artifacts-path', build, '-warnaserror', '--nologo'], { stdio: 'inherit', windowsHide: true })
assert.equal(compiled.status, 0, 'Failed to build simulator')
const simulator = join(build, 'bin/DecisionPlanning.Simulator/release/DecisionPlanning.Simulator.dll')
const scenario = JSON.stringify({
    Start: '2026-12-23', Days: 1,
    Personas: [{ Id: '!🧰', Seed: 7, Interests: { economy: 50 }, Overrides: { hidden_key: 1, HIDDEN_KEY: 2 } }],
    Activities: [{ Id: 'shop', Category: 'city', Module: 'shop', Interests: { economy: 1 }, MinMinutes: 20, MaxMinutes: 20 }],
    Initial: {}
})

function check(name, input, expectedError) {
    const path = join(root, name + '.json')
    const report = join(root, name + '-report')
    writeFileSync(path, input)
    const run = spawnSync('dotnet', [simulator, report, path], { encoding: 'utf8', windowsHide: true })
    if (expectedError) {
        assert.equal(run.status, 1, name)
        assert.match(run.stderr, expectedError, name)
        assert.doesNotMatch(run.stderr, /hidden_key/i, name)
        assert.equal(existsSync(report), false, name)
    } else {
        assert.equal(run.status, 0, run.stderr)
        const exported = JSON.parse(readFileSync(join(report, 'scenario.json'), 'utf8'))
        assert.equal(exported.Personas[0].Id, '!🧰')
        assert.deepEqual(exported.Personas[0].Overrides, { hidden_key: 1, HIDDEN_KEY: 2 })
    }
    console.log('PASS', name)
}

const utf32 = Buffer.alloc(Array.from(scenario).length * 4)
Array.from(scenario).forEach((c, i) => utf32.writeUInt32LE(c.codePointAt(0), i * 4))
for (const [name, bom, payload, replacement] of [
    ['utf8', '', Buffer.from(scenario), 'ff'],
    ['utf8bom', 'efbbbf', Buffer.from(scenario), 'ff'],
    ['utf16le', 'fffe', Buffer.from(scenario, 'utf16le'), '00d8'],
    ['utf16be', 'feff', Buffer.from(scenario, 'utf16le').swap16(), 'd800'],
    ['utf32le', 'fffe0000', utf32, '00001100'],
    ['utf32be', '0000feff', Buffer.from(utf32).swap32(), '00110000']
]) {
    const bytes = Buffer.concat([Buffer.from(bom, 'hex'), payload])
    check(name, bytes)
    // Replace the first ID character inside a quoted value. Lossy decoding would still parse this.
    const invalid = Buffer.from(replacement, 'hex')
    invalid.copy(bytes, bom.length / 2 + scenario.indexOf('!') * invalid.length)
    check('invalid-' + name, bytes, /encoding/i)
}
check('replay', readFileSync(join(root, 'utf8-report/scenario.json')))
check('duplicate-root', scenario.replace('"Days":1', '"Days":1,"Days":2'), /duplicate/i)
check('duplicate-nested', scenario.replace('HIDDEN_KEY', 'hidden_key'), /duplicate/i)
check('duplicate-escaped', scenario.replace('HIDDEN_KEY', '\\u0068idden_key'), /duplicate/i)
check('unpaired-surrogate', scenario.replace('!', '\\uD800'), /invalid scenario/i)
check('unknown-field', scenario.replace('"Days":1', '"Days":1,"hidden_key":0'), /invalid scenario/i)
console.log('Results in', root)
