// node scripts/test-playset.cjs --disposable-city [--curve] [--traffic] [--children] [--documents [--rejoin | --restart-client]] [--paths] [--properties [--gesture]] [--rebuilds] [--drag-host | --drag-client] [--nodes | --extreme] [--simulation]
// node scripts/test-playset.cjs --disposable-city --child-repair
// node scripts/test-playset.cjs --disposable-city --limits --drag-host
// CS2M_TEST_FAULTS build, CS2M_TEST_DISPOSABLE=1 and two local game profiles.
// Run edits in a fresh paused Plains city with exclusive use. Keep the client
// in the foreground for the tree gesture. For --drag-host or --drag-client,
// focus the indicated game window and leave its default tool active. Include
// --nodes on both runs to move the junctions after bending and before unbending.
// For the long bend use --extreme --drag-host on fresh Plains, then focus
// the client and run --extreme --drag-client in the same paused session.
'use strict'

const assert = require('node:assert/strict')
const net = require('node:net')
const { setTimeout: sleep } = require('node:timers/promises')
const { isDeepStrictEqual } = require('node:util')

const report = { ok: false }
const host = 47781
const client = 47782
const both = command => Promise.all([call(host, command), call(client, command)])

function call(port, command, timeoutMs = 33000) {
  return new Promise((resolve, reject) => {
    const socket = net.createConnection({ host: '127.0.0.1', port }, () => socket.write(command + '\n'))
    let response = ''
    const fail = reason => reject(Error(port + ' ' + command + ' failed (' + reason + ')'))
    socket.setEncoding('utf8')
    socket.setTimeout(timeoutMs, () => socket.destroy(Error('timeout')))
    socket.on('error', error => fail(error.message))
    socket.on('end', () => { if (!response.includes('\n')) fail('incomplete response') })
    socket.on('data', chunk => {
      response += chunk
      if (!response.includes('\n')) return
      socket.end()
      try {
        const result = JSON.parse(response.trim())
        if (result.ok !== true) fail(result.error || 'refused')
        else resolve(result)
      } catch { fail('invalid JSON') }
    })
  })
}

async function checkPair() {
  const [server, guest] = await both('status')
  for (const [peer, role, name] of [[server, 'SERVER', 'TestServer'], [guest, 'CLIENT', 'TestClient']]) {
    assert.ok(peer.role === role && peer.username === name && peer.status === 'PLAYING' &&
      peer.gameMode === 'Game' && peer.joinedCount === 2, 'Expected a two-player test city with ' + name)
  }
}

async function scan(port) {
  const deadline = Date.now() + 120000
  let restarts = 0
  while (Date.now() < deadline) {
    try {
      const result = await call(port, 'test_playset')
      if (result.done) return { ...result, restarts }
    } catch (error) {
      // Imports can finish during the first scan after joining. The probe
      // discards that snapshot. Restart only this read, never a tool action.
      if (error.message !== port + ' test_playset failed (prefabs changed during scan)' || restarts >= 2) throw error
      restarts++
      await sleep(500)
    }
    await sleep(50)
  }
  throw Error('Playset scan timed out on ' + port)
}

function compare(a, b) {
  const differences = []
  for (const key of ['total', 'count', 'missing', 'unattributed', 'hash', 'checked', 'unresolved']) {
    if (a[key] !== b[key]) differences.push(key)
  }
  assert.ok(Array.isArray(a.packages) && Array.isArray(b.packages), 'Package list unavailable')
  if (!isDeepStrictEqual(a.packages.slice().sort(), b.packages.slice().sort())) differences.push('packages')
  for (const category of ['code', 'sources', 'types']) {
    const index = result => {
      const rows = result[category]
      assert.ok(rows.length > 0, 'No ' + category + ' reported')
      const byName = new Map(rows.map(row => [row.name, row]))
      assert.equal(byName.size, rows.length, 'Duplicate ' + category + ' identifier')
      if (category !== 'code') assert.equal(rows.reduce((sum, row) => sum + row.count, 0), result.count)
      return byName
    }
    const left = index(a)
    const right = index(b)
    for (const name of new Set([...left.keys(), ...right.keys()])) {
      if (!isDeepStrictEqual(left.get(name), right.get(name))) differences.push(category + '/' + name)
    }
  }
  return differences
}

async function settled(revision) {
  const deadline = Date.now() + 45000
  let idle = 0, states, repairDeadline
  while (Date.now() < deadline) {
    states = await both('sync_status')
    for (const state of states) {
      assert.ok(state.received <= revision, 'Unexpected concurrent edit')
      if (state.failedRevision > 0 && state.failedRevision === revision && state.failure === 'ECS result differs from host') {
        repairDeadline ??= Date.now() + 2000
        if (Date.now() < repairDeadline) continue
      }
      assert.equal(state.failedRevision, 0, state.failure || 'Failed replay')
    }
    if (states.every(s => !s.failedRevision && !s.hasGap && !s.busy && !s.incoming && !s.outbox &&
      s.received === revision && s.applied === revision)) {
      if (++idle >= 2) return states
    } else idle = 0
    await sleep(125)
  }
  throw Error('Expected both peers idle at revision ' + revision + ', got ' + JSON.stringify(states))
}

async function emptySite() {
  // Keep the entire road and both bends inside the checked circle.
  for (const x of [-813, -710, -550, -625]) {
    for (const z of [90, -60, 60, -165, 165]) {
      const nearby = await both('nearby ' + x + ' ' + z + ' 48 all')
      if (nearby.some(r => r.count || r.truncated)) continue
      const buildings = await both('nearby_buildings ' + x + ' ' + z + ' 80')
      if (buildings.every(r => r.count === 0)) return { x, z }
    }
  }
  throw Error('No empty test site on Plains')
}

function compareCurve(actual, expected, tolerance = 0.02) {
  assert.equal(actual.length, 12)
  assert.equal(expected.length, 12)
  for (let i = 0; i < 12; i++) {
    assert.ok(Number.isFinite(actual[i]) && Math.abs(actual[i] - expected[i]) <= tolerance,
      'Unexpected Bezier coordinate ' + i + ': ' + actual[i] + ' vs ' + expected[i])
  }
}

async function previewDrag(port, id, curve, delta) {
  const receiver = port === host ? client : host
  const { durationMs } = await call(port, 'test_drag ' + id + ' ' + delta)
  const start = Date.now()
  const samples = []
  let cleared = false
  while (Date.now() - start < durationMs + 2000) {
    const { data } = await call(receiver, 'test_seen_preview')
    if (data.length) {
      assert.equal(data.length, 14)
      assert.equal(data[0], 3, 'Expected one temporary curve')
      const offset = data[5] - curve[3]
      assert.ok(offset / delta >= -0.001 && offset / delta <= 1.001)
      const shape = curve.slice()
      shape[3] += offset
      shape[6] += offset
      compareCurve(data.slice(2), shape)
      samples.push({ ms: Date.now() - start, offset })
    } else if (samples.length && Date.now() - start >= durationMs) {
      cleared = true
      break
    }
    await sleep(45)
  }
  report.previews.push({ port, receiver, samples, cleared, elapsedMs: Date.now() - start })
  assert.ok(new Set(samples.map(s => s.offset.toFixed(2))).size >= 2, 'No moving preview on other peer')
  const held = samples.filter(s => s.ms >= 400 && s.ms <= 1200 && Math.abs(s.offset - delta) <= 0.02)
  assert.ok(held.length >= 2 && held.at(-1).ms - held[0].ms > 550, 'Preview lost while holding the same point')
  assert.ok(cleared, 'Preview retained after cancellation')
  await settled(1)
  for (const result of await both('inspect_net ' + id)) compareCurve(result.items[0].curve, curve)
}

async function curveTest() {
  const steps = report.curve = []
  await checkPair()
  await settled(0)
  assert.equal((await call(host, 'test_speed')).speed, 0, 'Pause the disposable city first')
  for (const tile of await both('find_tile')) {
    assert.ok(Math.abs(tile.x + 623) < 2 && Math.abs(tile.z) < 2, 'Expected fresh Plains city')
  }
  const { x, z } = await emptySite()
  const old = await both('recent_edges')
  const baseline = await both('checksum')
  const area = 'nearby ' + x + ' ' + z + ' 48 road'
  const placement = await call(host, 'place_road ' + x + ' ' + (z - 32) + ' ' + x + ' ' + (z + 32) + ' Alley')
  assert.equal(placement.prefab, 'Alley')
  await settled(1)

  // A recent ID alone does not establish ownership. Require exactly one
  // new road on each peer in the previously empty area and verify its ends.
  const current = await both('recent_edges')
  const ids = current.map((r, i) => r.edges.filter(id => id > Math.max(0, ...old[i].edges)))
  assert.deepEqual(ids[0], ids[1])
  assert.equal(ids[0].length, 1)
  const id = ids[0][0]
  assert.ok(Number.isSafeInteger(id) && id > 0)
  let links
  async function inspect(revision, expected) {
    const states = await settled(revision)
    const counts = await both('checksum')
    const nearby = await both(area)
    const results = await both('inspect_net ' + id)
    steps.push({ revision, states, counts, results })
    for (const [i, result] of results.entries()) {
      assert.equal(counts[i].roadEdges, baseline[i].roadEdges + 1)
      assert.equal(nearby[i].count, 1)
      assert.equal(nearby[i].items[0].netId, id)
      assert.equal(result.items.length, 1)
      const item = result.items[0]
      assert.equal(item.id, id)
      assert.match(item.key, /:Alley$/)
      assert.match(item.links, /^[1-9]\d*,[1-9]\d*$/)
      links ??= item.links
      assert.equal(item.links, links)
      const c = item.curve
      assert.ok(Math.abs(c[0] - x) <= 0.02 && Math.abs(c[9] - x) <= 0.02 &&
        Math.abs(c[2] - (z - 32)) <= 0.02 && Math.abs(c[11] - (z + 32)) <= 0.02, 'Unexpected road endpoints')
      compareCurve(c, expected ?? results[0].items[0].curve)
    }
    return results[0].items[0].curve
  }

  let curve = await inspect(1)
  report.previews = []
  await previewDrag(client, id, curve, 10)
  await previewDrag(host, id, curve, -10)
  for (const [port, delta, revision] of [[client, 10, 2], [host, -10, 3]]) {
    await checkPair()
    const expected = curve.slice()
    expected[3] += delta
    expected[6] += delta
    const move = await call(port, 'test_move_curve ' + id + ' ' + delta)
    assert.equal(move.id, id)
    compareCurve(move.curve, expected)
    curve = await inspect(revision, expected)
  }

  // Never bulldoze after any failed assertion or retry a timed-out command.
  await checkPair()
  await settled(3)
  const removal = await call(client, 'bulldoze_net ' + id)
  assert.equal(removal.requestedNetId, id)
  const states = await settled(4)
  const counts = await both('checksum')
  const results = await both('inspect_net ' + id)
  steps.push({ revision: 4, states, counts, results })
  for (const [i, result] of results.entries()) {
    assert.equal(result.items.length, 0)
    assert.equal(counts[i].roadEdges, baseline[i].roadEdges)
  }
  for (const nearby of await both(area)) assert.equal(nearby.count, 0)
}

async function scenario(name) {
  const steps = report[name] = []
  let revision = (await call(host, 'sync_status')).applied
  await settled(revision)
  assert.equal((await call(host, 'test_speed')).speed, 0)
  for (const tile of await both('find_tile'))
    assert.ok(Math.abs(tile.x + 623) < 2 && Math.abs(tile.z) < 2, 'Expected Plains')
  async function edit(port, command) {
    await checkPair()
    const reply = await call(port, command)
    await settled(++revision)
    steps.push({ revision, command, port, reply })
    return reply
  }
  async function together(command) {
    const [a, b] = await both(command)
    assert.deepEqual(a, b, command + ' differs between peers')
    return a
  }
  return { edit, together, steps, verifyIdle: () => settled(revision) }
}

// Reproduce the medium road rebuilds seen on Plains. Local IDs change on
// each start, so only use the original road when its anchors match on both PCs.
async function rebuilds() {
  const { edit, steps } = await scenario('rebuilds')
  const key = 'cm1|-28401|44244|-136491|2|e0,112|RoadPrefab:Medium Road'
  const targets = (await both('nearby -284 -1365 160 road')).map(r => r.items.filter(e => e.key === key))
  assert.equal(targets[0].length, 1, 'Expected unmodified Medium Road on Plains')
  assert.deepEqual(targets[0], targets[1])
  const id = targets[0][0].netId
  const read = async () => {
    const [a, b] = (await both('inspect_net ' + id)).map(r => r.items[0])
    assert.ok(a && b && a.links && a.links === b.links)
    compareCurve(a.curve, b.curve)
    return a
  }
  const initial = await read()
  let curve = initial.curve.slice()
  for (const [i, dx] of [10, -20, 32, -40, 18, -50, 25, 25].entries()) {
    const reply = await edit(i % 2 ? host : client, 'test_move_curve ' + id + ' ' + dx)
    curve[3] += dx
    curve[6] += dx
    compareCurve(reply.curve, curve)
    const current = await read()
    assert.equal(current.links, initial.links)
    compareCurve(current.curve, curve)
    const checksums = await both('checksum')
    steps.at(-1).checksums = checksums
    assert.equal(checksums[0].registered, checksums[1].registered)
    assert.equal(checksums[0].hash, checksums[1].hash, 'Rebuild changed object bindings')
  }
  compareCurve((await read()).curve, initial.curve)
}

// Terrain readback is asynchronous and separate from the object registry.
// Drill down to individual samples only when the aggregate digests disagree.
async function groundComparison(extended = false) {
  const command = extended ? 'test_ground extended' : 'test_ground'
  const [a, b] = await both(command)
  assert.equal(a.tiles, b.tiles)
  assert.equal(a.step, b.step)
  assert.equal(a.count, b.count)
  const result = { extended, count: a.count, hashes: [a.hash, b.hash], differences: 0, maxMm: 0, examples: [] }
  if (a.hash === b.hash) return result
  let checked = 0
  for (let tile = 0; tile < a.tiles; tile++) {
    const [left, right] = await both(command + ' ' + tile)
    for (const field of ['x', 'z', 'width', 'step']) assert.equal(left[field], right[field])
    assert.equal(left.mm.length, right.mm.length)
    checked += left.mm.length
    for (let i = 0; i < left.mm.length; i++) {
      const diff = left.mm[i] - right.mm[i]
      if (!diff) continue
      result.differences++
      result.maxMm = Math.max(result.maxMm, Math.abs(diff))
      if (result.examples.length < 4) result.examples.push({
        x: left.x + i % left.width * left.step, z: left.z + Math.floor(i / left.width) * left.step, diff
      })
    }
  }
  assert.equal(checked, a.count, 'Incomplete terrain sample grid')
  assert.ok(result.differences, 'Terrain changed during readback')
  return result
}

async function inspectRoads(ids) {
  assert.ok(ids.length && ids.length <= 100 && ids.every(id => Number.isSafeInteger(id) && id > 0))
  const [a, b] = await both('inspect_net ' + ids.join(' '))
  assert.equal(a.items.length, ids.length)
  assert.equal(b.items.length, ids.length)
  return ids.map((id, i) => {
    const left = a.items[i], right = b.items[i]
    for (const edge of [left, right]) {
      assert.equal(edge.id, id)
      assert.ok(edge.key.endsWith('|RoadPrefab:Medium Road'))
      assert.match(edge.links, /^[1-9]\d*,[1-9]\d*$/)
    }
    assert.equal(left.links, right.links)
    compareCurve(left.curve, right.curve)
    const links = left.links.split(',').map(Number)
    assert.ok(links.every(Number.isSafeInteger))
    return { id, links, curve: left.curve }
  })
}

async function roadGesture(steps, row, inspect, initialGround) {
  await checkPair()
  const { port, id, dx, dz } = row
  const receiver = port === host ? client : host
  row.revision = (await call(port, 'sync_status')).applied + 1
  row.samples = 0
  const committed = await inspect()
  steps.push(row)
  await call(port, 'test_property arm')
  const start = Date.now()
  await call(port, 'test_gesture ' + id + ' ' + dx + ' ' + dz + (row.node ? ' node' : ''))
  while (Date.now() - start < 10000) {
    const [frame, status] = await Promise.all([call(receiver, 'test_seen_preview'), call(port, 'test_gesture')])
    row.status = status
    if (frame.data.length) row.samples++
    if (status.queued) break
    if (!row.previewChecked && frame.data.length && status.held >= 6 && status.state === 'held') {
      // The preview moves while the simulated roads on both peers stay put.
      const current = await inspect()
      if ((await call(port, 'test_gesture')).state === 'held') {
        assert.deepEqual(current, committed, 'Road entered the simulation during a Move It preview')
        row.previewChecked = true
      }
    }
    await sleep(45)
  }
  assert.ok(row.status?.queued && row.status.id === id && row.status.held >= 26, 'Move It did not complete the road drag')
  await settled(row.revision)
  row.actual = await inspect()
  const appliedAt = Date.now()
  row.checksums = await both('checksum')
  const sameRegistry = ([a, b]) => a.hash === b.hash && a.registered === b.registered
  if (!sameRegistry(row.checksums)) {
    // The independent sector survey runs every five seconds. No repeated edit
    // or repair request here. Retain the first mismatch even if it recovers.
    row.initialChecksums = row.checksums
    // The diagnostic checksum rebuilds the sector table. Allow two normal
    // checksum cycles and the associated survey to finish between probes.
    while (Date.now() - appliedAt < 24000 && !sameRegistry(row.checksums)) {
      await sleep(12000)
      row.checksums = await both('checksum')
    }
    await settled(row.revision)
    row.registryWaitMs = Date.now() - appliedAt
  }
  assert.equal(row.checksums[0].registered, row.checksums[1].registered, 'Road drag changed object counts')
  assert.equal(row.checksums[0].hash, row.checksums[1].hash, 'Road drag changed object bindings')
  assert.ok(row.previewChecked, 'Could not verify the committed road during the drag')
  assert.ok(row.samples > 0, 'No remote preview during the road drag')
  await sleep(1000)
  row.ground = await groundComparison(initialGround.extended)
  if (!initialGround.differences)
    assert.equal(row.ground.differences, 0, 'Road drag left different terrain heights')
}

function shiftedHandles(curve, dx, dz) {
  const expected = curve.slice()
  for (const i of [3, 6]) {
    expected[i] += dx
    expected[i + 2] += dz
  }
  return expected
}

function displacement(before, after, offset) {
  return { dx: after[offset] - before[offset], dz: after[offset + 2] - before[offset + 2] }
}

const plainsBends = [
  ['cm1|-28401|44244|-136491|2|e0,112|RoadPrefab:Medium Road', 148.35873, -32.45874],
  ['cm1|-28453|44431|-123291|2|e-1,152|RoadPrefab:Medium Road', 250.57315, 301.04309]
]

// Reproduce both manual bends via Move It's own multi-frame tool updates.
// The client run retraces the host drag in reverse on the same pair.
async function dragSegments(port, direction = 1, run) {
  const { steps } = run ?? await scenario('roadGestures')
  const ground = run?.ground ?? (report.initialGround = await groundComparison())
  const drags = direction < 0 ? plainsBends.slice().reverse() : plainsBends
  for (const [key, dx, dz] of drags) {
    const find = (await both('nearby -284 -1300 205 road')).map(r => r.items.filter(e => e.key === key))
    assert.equal(find[0].length, 1)
    assert.deepEqual(find[0], find[1])
    const id = find[0][0].netId
    const inspect = async () => (await inspectRoads([id]))[0].curve
    const before = await inspect()
    const expected = shiftedHandles(before, direction * dx, direction * dz)
    const row = { port, id, dx: direction * dx, dz: direction * dz, before, expected }
    await roadGesture(steps, row, async () => {
      const actual = await inspect()
      row.measured = displacement(before, actual, 3)
      return actual
    }, ground)
    compareCurve(row.actual, expected)
  }
}

// Moving nodes changes the segment keys. Resolve the chain from the one
// stationary end on each run, including a client run in a separate process.
async function plainsRoads() {
  const nearby = (await both('nearby -284 -1300 205 road')).map(result => {
    assert.ok(!result.truncated)
    return result.items.filter(e => e.key.endsWith('|RoadPrefab:Medium Road')).map(e => e.netId).sort((a, b) => a - b)
  })
  assert.deepEqual(nearby[0], nearby[1])
  const roads = await inspectRoads(nearby[0])
  function uniqueRoad(match) {
    const matches = roads.filter(match)
    assert.equal(matches.length, 1, 'Expected a unique Medium Road segment on Plains')
    return matches[0]
  }
  const first = uniqueRoad(e => Math.hypot(e.curve[0] + 283.7882, e.curve[2] + 1420.905) < 0.02)
  const second = uniqueRoad(e => e.links[0] === first.links[1])
  assert.equal(new Set([...first.links, ...second.links]).size, 3)
  assert.ok(Math.hypot(first.curve[9] - second.curve[0], first.curve[11] - second.curve[2]) <= 0.02,
    'Roads disagree on the position of the shared node')
  return [first, second]
}

async function dragJunctions(port, direction = 1) {
  const { steps } = await scenario('nodeGestures')
  report.initialNodeGround = await groundComparison()
  let before = await plainsRoads()
  const [first, second] = before
  const ids = before.map(e => e.id)
  // Verify both starting positions before issuing the first gesture. A second
  // forward run or a reverse run on a fresh city would move the wrong points.
  const moves = [
    [second, -195.177, 65.447, -284.83234, -1156.90686],
    [first, 134.72266, -73.24829, -284.2312, -1308.906]
  ]
  for (const [{ curve }, dx, dz, x, z] of moves) {
    assert.ok(Math.hypot(curve[9] - x - (direction < 0 ? dx : 0), curve[11] - z - (direction < 0 ? dz : 0)) <= 0.02,
      'Unexpected starting position for the requested node drag direction')
  }
  if (direction < 0) moves.reverse()
  for (const [{ links }, dx, dz] of moves) {
    const id = links[1]
    const row = { port, id, dx: direction * dx, dz: direction * dz, node: true, before }
    await roadGesture(steps, row, () => inspectRoads(ids), report.initialNodeGround)
    for (const [i, edge] of row.actual.entries()) {
      assert.deepEqual(edge.links, before[i].links)
      const c = edge.curve, original = before[i].curve
      for (const [side, node] of edge.links.entries()) {
        const end = side * 9, handle = side ? 6 : 3
        const moved = node === id
        assert.ok(Math.abs(c[end] - original[end] - (moved ? row.dx : 0)) <= 0.02 &&
          Math.abs(c[end + 2] - original[end + 2] - (moved ? row.dz : 0)) <= 0.02,
          'Unexpected endpoint displacement at node ' + node)
        const length = Math.hypot(...[0, 1, 2].map(axis => c[handle + axis] - c[end + axis]))
        assert.ok(length < 1024, 'Oversized Bezier handle on road ' + edge.id + ' at node ' + node)
      }
    }
    before = row.actual
  }
}

// Exercise the diagnostic pointer limit on one axis and then on both.
// Check the return path too. An inverse displacement is a new tool gesture.
async function limitBends(port) {
  const { steps } = await scenario('limitBends')
  const ground = report.initialLimitGround = await groundComparison(true)
  assert.equal(ground.differences, 0)
  const initial = await plainsRoads()
  const ids = initial.map(e => e.id)
  // The first segment exposed a stale handle after the other peer moved
  // the shared junction back. Test the first drag after switching authors.
  for (const [index, x, z] of [[0, -2531.828277, 977.872067], [1, -640, -3200], [1, 3200, 3200]]) {
    const id = ids[index]
    for (const sign of [1, -1]) {
      const before = await inspectRoads(ids)
      const dx = sign * x, dz = sign * z
      const row = { port, id, dx, dz, before }
      await roadGesture(steps, row, () => inspectRoads(ids), ground)
      for (const [i, edge] of row.actual.entries()) {
        assert.deepEqual(edge.links, initial[i].links)
        const expected = i === index && sign === 1 ? shiftedHandles(initial[i].curve, x, z) : initial[i].curve
        compareCurve(edge.curve, expected)
      }
    }
  }
}

// Replay the long Plains bend in two processes. Use the measured curves to
// identify each end of the run without persisting session-specific NetIds.
async function extremeBends(port, direction = 1) {
  const forward = direction === 1
  assert.ok((forward && port === host) || (direction === -1 && port === client))
  const { steps } = await scenario('extremeBends')
  const ground = report.initialExtremeGround = await groundComparison(true)
  assert.equal(ground.differences, 0, 'Expected matching terrain before the extreme bend')
  let before = await plainsRoads()
  const ids = before.map(e => e.id)
  const links = before.map(e => e.links)
  const clean = [
    [-283.788239, 442.444244, -1420.90515, -283.935883, 442.444275, -1383.57214,
      -284.083557, 442.444275, -1346.23914, -284.2312, 442.444244, -1308.906],
    [-284.2312, 442.444244, -1308.90564, -284.43158, 442.231873, -1258.23938,
      -284.631958, 442.849518, -1207.57312, -284.832336, 446.168549, -1156.90686]
  ]
  const bent = plainsBends.map(([, dx, dz], i) => shiftedHandles(clean[i], dx, dz))
  const junction = [-284.2312, 442.444244, -1308.90564, -98.9174347, 442.231873, -805.758667,
    -164.176819, 442.849518, -733.2768, -480.009338, 446.168549, -1091.45984]
  // Only the final handles were recorded. Split their total displacement
  // into two separate releases to exercise the intermediate rebuild.
  const intermediate = shiftedHandles(junction, 190, -405)
  const extreme = shiftedHandles(junction, -618.1425 - junction[3], -3647.45679 - junction[5])
  const moves = [
    { node: true, dx: -195.177, dz: 65.447, from: bent[1], to: junction },
    { ...displacement(junction, intermediate, 3), from: junction, to: intermediate },
    { ...displacement(intermediate, extreme, 3), from: intermediate, to: extreme }
  ]

  function verifyPair(roads, expected) {
    for (const [i, edge] of roads.entries()) {
      assert.deepEqual(edge.links, links[i])
      // Allow cumulative float rounding when retracing kilometre-scale
      // handles. inspectRoads still compares the two peers at 2 cm.
      compareCurve(edge.curve, expected[i], forward ? 0.02 : 0.05)
    }
  }
  if (forward) {
    verifyPair(before, clean)
    await dragSegments(host, 1, { steps, ground })
    before = await inspectRoads(ids)
  } else moves.reverse()

  for (const { node = false, dx, dz, from, to } of moves) {
    verifyPair(before, [bent[0], forward ? from : to])
    const id = node ? before[1].links[1] : ids[1]
    const expected = forward ? to : from
    const row = { port, id, node, dx: direction * dx, dz: direction * dz, before, expected }
    await roadGesture(steps, row, async () => {
      const roads = await inspectRoads(ids)
      row.measured = displacement(before[1].curve, roads[1].curve, node ? 9 : 3)
      return roads
    }, ground)
    verifyPair(row.actual, [bent[0], expected])
    assert.ok(Math.abs(row.measured.dx - row.dx) <= 0.02 && Math.abs(row.measured.dz - row.dz) <= 0.02,
      'Unexpected Move It displacement at revision ' + row.revision)
    before = row.actual
  }
  if (!forward) await dragSegments(client, -1, { steps, ground })
  report.finalExtremeRoads = await inspectRoads(ids)
  verifyPair(report.finalExtremeRoads, forward ? [bent[0], extreme] : clean)
}

async function traffic() {
  const { edit, together, steps } = await scenario('traffic')
  const initial = await call(host, 'test_traffic find')
  const prefix = 'test_traffic ' + initial.node + ' ' + initial.edge + ' '
  const read = () => together(prefix + 'read')
  assert.deepEqual(await read(), initial)
  assert.equal(initial.signs, 'clear')
  assert.equal(initial.lanes, 'clear')
  for (const port of [client, host]) {
    for (const [command, restore, field] of [['link', 'unlink', 'lanes'], ['yield', 'restore', 'signs']]) {
      await edit(port, prefix + command)
      const applied = await read()
      steps.at(-1).actual = applied
      assert.deepEqual(applied, { ...initial, [field]: 'applied' })
      await edit(port, prefix + restore)
      const restored = await read()
      steps.at(-1).actual = restored
      assert.deepEqual(restored, initial)
    }
  }
}

async function children() {
  const { edit, together, steps } = await scenario('children')
  const site = 'nearby -710 120 22 all'
  assert.equal((await together(site)).count, 0)
  const min = (await together('test_property arm')).firstId
  await edit(client, 'place_road -710 104 -710 136 Alley')
  const street = await together('nearby -710 120 22 road')
  assert.equal(street.count, 1)
  const owner = street.items[0].netId
  assert.ok(owner >= min)
  const read = 'test_children ' + owner
  const before = await together(read)
  assert.equal(before.records, 0)
  assert.equal(before.items.length, 1)
  let light = before.items[0]
  assert.ok(light.eligible && light.id >= min)
  assert.match(light.name, /Streetlight/)
  for (const [remove, refresh] of [[client, host], [host, client]]) {
    await edit(remove, read + ' ' + light.id)
    const after = await together(read)
    steps.at(-1).actual = after
    assert.equal(after.records, 1)
    assert.equal(after.items.length, 0)
    await edit(refresh, read + ' reset')
    const restored = await together(read)
    steps.at(-1).actual = restored
    assert.equal(restored.records, 0)
    assert.equal(restored.items.length, 1)
    assert.equal(restored.items[0].name, light.name)
    assert.ok(restored.items[0].eligible && restored.items[0].id > light.id)
    light = restored.items[0]
    assert.ok((await together('inspect_net ' + owner)).items[0].witness)
  }
  await edit(client, 'bulldoze_net ' + owner)
  assert.equal((await together(site)).count, 0)
}

// Inject drift on the client only. Observe normal background reconciliation
// without submitting an edit or asking either peer to resync.
async function verifyChildRepair() {
  await checkPair()
  assert.equal((await call(host, 'test_speed')).speed, 0, 'Pause the disposable Plains city first')
  const revision = (await call(host, 'sync_status')).applied
  const result = report.childRepair = { revision, polls: 0 }
  await settled(revision)
  const { ids } = await call(client, 'test_child_drift find')
  assert.ok(Array.isArray(ids) && ids.length === 4 && new Set(ids).size === 4 &&
    ids.every(id => Number.isSafeInteger(id) && id > 0), 'Expected four distinct Plains children')
  result.ids = ids
  const command = 'inspect_net ' + ids.join(' ')
  async function inspect(port, timeoutMs) {
    const { items } = await call(port, command, timeoutMs)
    return items.map(({ id, key, detail, links }) => ({ id, key, detail, links }))
  }
  async function snapshot() {
    const states = await settled(revision)
    const [server, guest] = await Promise.all([inspect(host), inspect(client)])
    const hashes = (await both('checksum')).map(row => row.hash)
    return { states, server, guest, hashes }
  }

  const before = result.before = await snapshot()
  assert.deepEqual(before.server.map(row => row.id), ids, 'Expected four Plains children')
  for (const [index, row] of before.server.entries()) {
    assert.match(row.key, index < 2 ? /\|StaticObjectPrefab:TrainPowerPole01$/ : /\|StaticObjectPrefab:GreenBush/)
    assert.ok(row.detail && row.links && row.links !== '?', 'Missing child identity')
  }
  assert.deepEqual(before.guest, before.server, 'Child identities differ before drift')
  assert.equal(before.hashes[0], before.hashes[1], 'Cities differ before drift')

  const { shifted, ids: moved } = await call(client, 'test_child_drift')
  const start = Date.now()
  result.shifted = shifted
  assert.deepEqual(moved, ids, 'Drift targets changed after discovery')
  assert.equal(shifted, ids.length)
  // The first read may already see repaired children. The probe confirms
  // the number actually moved, independently of our sampling interval.
  const deadline = start + 30000
  while (Date.now() < deadline) {
    const current = await inspect(client, Math.max(1, deadline - Date.now()))
    result.polls++
    if (result.polls === 1) {
      result.immediate = current
      result.changedKeys = current.filter(row => row.key !== before.server.find(item => item.id === row.id)?.key).length
    }
    result.last = current
    result.elapsedMs = Date.now() - start
    if (isDeepStrictEqual(current, before.server)) break
    await sleep(Math.min(125, Math.max(0, deadline - Date.now())))
  }
  assert.deepEqual(result.last, before.server, 'Client children did not recover within 30 seconds')
  assert.ok(result.elapsedMs <= 30000, 'Child repair exceeded 30 seconds')
  const after = result.after = await snapshot()
  assert.deepEqual(after.server, before.server, 'Client drift changed the host')
  assert.deepEqual(after.guest, before.server, 'Child identities changed after repair')
  assert.deepEqual(after.hashes, before.hashes, 'Automatic repair did not restore both city hashes')
}

async function documents(rejoin = false, restart = false) {
  const { edit, together, steps, verifyIdle } = await scenario('documents')
  const { x, z } = await emptySite()
  const min = (await together('test_property arm')).firstId
  await edit(client, 'place_road ' + x + ' ' + (z - 32) + ' ' + x + ' ' + (z + 32) + ' Alley')
  const site = 'nearby ' + x + ' ' + z + ' 48 road'
  const { items, count } = await together(site)
  assert.equal(count, 1)
  const id = items[0].netId
  assert.ok(id >= min)
  const paint = 'test_paint ' + id
  const original = await together(paint)
  assert.equal(original.state, 'empty')
  for (const [port, command, state] of [[client, 'create', 'solid'], [host, 'change', 'dashed'], [client, 'remove', 'empty']]) {
    await edit(port, paint + ' ' + command)
    const actual = await together(paint)
    steps.at(-1).actual = actual
    assert.equal(actual.state, state)
    if (state === 'empty') assert.deepEqual(actual, original)
    else assert.ok(actual.bytes > 0 && actual.hash !== original.hash)
  }
  await edit(host, 'bulldoze_net ' + id)
  assert.equal((await together(site)).count, 0)
  const second = (await together('test_property arm')).firstId
  await edit(client, 'place_road ' + x + ' ' + (z - 32) + ' ' + x + ' ' + (z + 32) + ' Alley')
  const secondRoad = await together(site)
  assert.equal(secondRoad.count, 1)
  const owner = secondRoad.items[0].netId
  assert.ok(owner >= second && owner !== id)
  const builder = 'test_builder ' + owner
  const initial = await together(builder)
  assert.equal(initial.prefab, 'Alley')
  assert.ok(initial.samePrefab)
  async function adjust(port, command, name) {
    const queued = await edit(port, builder + ' ' + command)
    const actual = await together(builder)
    steps.at(-1).actual = actual
    assert.equal(actual.name, 'CS2M ' + name + ' ' + owner)
    assert.equal(actual.prefab, queued.prefab)
    assert.equal(actual.hash, queued.hash)
    assert.ok(actual.lanes > 0 && actual.samePrefab && actual.shared && actual.tagged)
  }
  await adjust(client, 'create', 'Probe')
  if (!restart) await adjust(host, 'rename', 'Renamed')
  if (!rejoin && !restart) {
    await edit(host, 'bulldoze_net ' + owner)
    assert.equal((await together(site)).count, 0)
    return
  }
  const marking = 'test_paint ' + owner
  const road = await together(builder)
  await edit(host, marking + ' create')
  const line = await together(marking)
  assert.equal(line.state, 'solid')
  const shape = await together('inspect_net ' + owner)
  const prior = await call(client, 'status')
  const start = Date.now()
  if (restart) console.error('Restart TestClient now and rejoin the same server. Leave TestServer running.')
  else await call(client, 'test_timeout')
  let loaded = false, away = false
  while (Date.now() - start < (restart ? 600000 : 90000)) {
    await sleep(restart ? 700 : 250)
    if (restart) {
      const current = await call(host, 'status')
      if (current.joinedCount === 1) away = true
      if (!away || current.joinedCount !== 2) continue
    }
    const now = await call(client, 'status')
    if (now.status === 'LOADING_MAP') loaded = true
    if (loaded && now.status === 'INACTIVE') throw Error('Client disconnected while restoring the city')
    if (now.status === 'PLAYING' && now.playerId !== prior.playerId && now.joinedCount === 2) {
      assert.ok(restart ? away : loaded, 'No map reload observed')
      await checkPair()
      await verifyIdle()
      report.rejoin = { ms: Date.now() - start, restart, line, road }
      assert.deepEqual(await together(marking), line)
      assert.deepEqual(await together(builder), road)
      assert.deepEqual(await together('inspect_net ' + owner), shape)
      if (restart) await adjust(client, 'rename', 'Renamed')
      await edit(client, marking + ' remove')
      assert.equal((await together(marking)).state, 'empty')
      await edit(host, 'bulldoze_net ' + owner)
      assert.equal((await together(site)).count, 0)
      return
    }
  }
  throw Error('Client did not return after test timeout')
}

async function gesture(port, id, delta) {
  const { together } = await scenario('gesture')
  const before = (await call(host, 'sync_status')).applied
  const tree = async () => {
    const item = (await together('nearby -813 90 2 tree')).items.find(t => t.netId === id)
    assert.ok(item, 'Test tree missing')
    return item
  }
  const original = await tree()
  const receiver = port === host ? client : host
  const start = Date.now()
  const samples = []
  const result = { port, id, original, samples }
  report.gestures ??= []
  report.gestures.push(result)
  await call(port, 'test_gesture ' + id + ' ' + delta)
  while (Date.now() - start < 10000) {
    const [frame, status] = await Promise.all([call(receiver, 'test_seen_preview'), call(port, 'test_gesture')])
    result.status = status
    if (frame.data.length) samples.push({ ms: Date.now() - start, data: frame.data })
    if (status.queued) break
    await sleep(45)
  }
  assert.ok(result.status.queued && result.status.held >= 4, 'Move It did not complete a drag')
  await settled(before + 1)
  result.actual = await tree()
  assert.ok(Math.abs(result.actual.x - original.x - delta) <= 0.02 && Math.abs(result.actual.z - original.z) <= 0.02)
  assert.ok(samples.some(s => Math.hypot(s.data[2] - result.actual.x, s.data[4] - result.actual.z) <= 0.1),
    'No moved tree at the receiving renderer')
  await sleep(1000)
  assert.equal((await call(receiver, 'test_seen_preview')).data.length, 0)
}

async function properties(withGesture = false) {
  const { edit, together, verifyIdle } = await scenario('properties')
  async function property(port, id, key) {
    const prefix = 'test_property ' + id + ' ' + key + ' '
    const original = (await together(prefix + 'read')).value
    const changed = await edit(port, prefix + 'apply')
    assert.equal(changed.before, original)
    assert.notEqual(changed.after, original)
    assert.equal((await together(prefix + 'read')).value, changed.after)
    await edit(port, prefix + 'restore')
    assert.equal((await together(prefix + 'read')).value, original)
  }

  const district = (await call(client, 'test_property arm')).firstId
  await edit(client, 'place_area district -670 -50')
  const areas = (await together('test_areas')).items.filter(a => a.id >= district)
  assert.equal(areas.length, 1)
  assert.equal(areas[0].kind, 'district')
  await property(client, areas[0].id, 'hovercolors.district.v1')
  await edit(client, 'remove_area ' + areas[0].id)
  assert.ok(!(await together('test_areas')).items.some(a => a.id === areas[0].id))

  await pathSegment({ edit, together }, 'AutomaticStairs_PedestrianStairs', property)
  const area = 'nearby -813 90 2 tree'
  assert.equal((await together(area)).count, 0)
  const first = (await together('test_property arm')).firstId
  await edit(host, 'place_tree -813 90')
  const trees = await together(area)
  assert.equal(trees.count, 1)
  const id = trees.items[0].netId
  assert.ok(id >= first)
  report.hovers = []
  for (const [port, mode] of [[client, 'target'], [host, 'brush'], [client, 'delete']]) {
    const receiver = port === host ? client : host
    const start = Date.now()
    await call(port, 'test_hover ' + id + ' ' + mode)
    let seen, cleared = false
    while (Date.now() - start < 2400) {
      const { data } = await call(receiver, 'test_seen_preview')
      if (data.length) {
        assert.equal(data.length, 14)
        assert.equal(data[0], mode === 'delete' ? -1 : 1)
        if (mode === 'brush') assert.equal(data[1], 10)
        assert.ok(Math.hypot(data[2] + 813, data[4] - 90) <= 2)
        seen ??= { ms: Date.now() - start, data }
      } else if (seen) {
        cleared = true
        break
      }
      await sleep(45)
    }
    report.hovers.push({ port, mode, seen, cleared })
    assert.ok(seen && cleared, 'No temporary ' + mode + ' preview on other peer')
    await verifyIdle()
    assert.equal((await together(area)).items[0].netId, id)
  }
  await property(host, id, 'edt.scale.v1')
  const tree = 'test_tree_edit ' + id
  const original = await together(tree)
  for (const [field, enabled, value] of [['prevent', original.canPrevent, !original.prevent],
    ['lock', original.canLock, !original.lock], ['age', original.canAge, original.age === 2 ? 1 : 2]]) {
    assert.ok(enabled, 'Missing tree edit support in this playset: ' + field)
    for (const [port, target] of [[client, value], [host, original[field]]]) {
      await edit(port, tree + ' ' + field + ' ' + Number(target))
      assert.equal((await together(tree))[field], target)
    }
  }
  // Both probes are armed for this tree until the next test_property arm.
  if (withGesture) {
    await gesture(client, id, 1)
    await gesture(host, id, -1)
  }
}

async function pathSegment({ edit, together }, name, property) {
  const site = 'nearby -710 132 34 all'
  for (const peers of await both(site)) assert.ok(!peers.count && !peers.truncated, 'Path test site occupied')
  const minId = (await call(host, 'test_property arm')).firstId
  await edit(client, 'place_road -710 108 -710 156 ' + name)
  const edges = (await both('recent_edges')).map(r => r.edges.filter(e => e >= minId))
  assert.deepEqual(edges[0], edges[1])
  assert.equal(edges[0].length, 1)
  const id = edges[0][0]
  const inspect = 'inspect_net ' + id
  const path = (await together(inspect)).items[0]
  assert.ok(path.key.endsWith(':' + name), 'Unexpected path prefab ' + path.key)
  assert.ok(Math.hypot(path.curve[0] + 710, path.curve[2] - 108) < 0.02 &&
    Math.hypot(path.curve[9] + 710, path.curve[11] - 156) < 0.02)
  if (property) {
    await property(client, id, 'paths.style.v1')
    assert.equal((await together(inspect)).items[0].key, path.key)
  }
  await edit(property ? host : client, 'bulldoze_net ' + id)
  assert.equal((await together(inspect)).items.length, 0)
}

async function paths() {
  const session = await scenario('paths')
  const lists = (await both('test_networks')).map(r => r.names.filter(n => n.endsWith(' Pathway Small')).sort())
  assert.deepEqual(lists[0], lists[1])
  assert.equal(lists[0].length, 8, 'Expected eight path surfaces in this playset')
  for (const name of lists[0]) await pathSegment(session, name)
}

// Exercise the loaded simulation systems. Frame counters can differ while the
// client follows the host, so compare progress per peer, not wall-clock ticks.
async function simulation() {
  const { verifyIdle } = await scenario('simulation')
  const before = await both('checksum')
  const samples = report.simulation
  samples.push(before)
  try {
    await call(host, 'speed 1')
    for (let i = 0; i < 6; i++) {
      await sleep(5000)
      await checkPair()
      samples.push(await both('checksum'))
    }
  } finally {
    await call(host, 'speed 0')
  }
  await sleep(1500)
  await verifyIdle()
  const after = await both('checksum')
  samples.push(after)
  for (const [i, speed] of (await both('test_speed')).entries()) {
    assert.equal(speed.speed, 0)
    assert.ok(after[i].frameIndex > before[i].frameIndex, 'Simulation did not advance on peer ' + i)
  }
}

async function main() {
  const args = process.argv.slice(2)
  assert.ok(args.includes('--disposable-city') && args.every(a =>
    ['--disposable-city', '--curve', '--properties', '--gesture', '--traffic', '--paths', '--documents', '--rejoin', '--restart-client', '--children', '--child-repair', '--rebuilds', '--drag-host', '--drag-client', '--nodes', '--extreme', '--limits', '--simulation', '--version-fixture'].includes(a)),
    'Usage: node scripts/test-playset.cjs --disposable-city [--curve] [--properties [--gesture]] [--traffic] [--documents [--rejoin | --restart-client]] [--paths] [--children] [--rebuilds] [--drag-host | --drag-client] [--nodes | --extreme | --limits] [--simulation] [--version-fixture] or --disposable-city --child-repair')
  if (args.includes('--child-repair')) {
    assert.ok(args.every(a => a === '--disposable-city' || a === '--child-repair'), 'Run --child-repair separately')
    await verifyChildRepair()
    report.ok = true
    return
  }
  assert.ok(!args.includes('--drag-host') || !args.includes('--drag-client'), 'Focus one Move It window per run')
  assert.ok(!args.includes('--nodes') || args.includes('--drag-host') || args.includes('--drag-client'),
    '--nodes requires --drag-host or --drag-client')
  for (const mode of ['--extreme', '--limits']) {
    if (!args.includes(mode)) continue
    assert.ok(args.includes('--drag-host') || args.includes('--drag-client'), mode + ' requires --drag-host or --drag-client')
    assert.ok(args.every(a => ['--disposable-city', '--drag-host', '--drag-client', mode, '--version-fixture'].includes(a)),
      'Run ' + mode + ' separately on paused Plains')
  }
  assert.ok(!args.includes('--gesture') || args.includes('--properties'), '--gesture requires --properties')
  assert.ok(!args.includes('--rejoin') || args.includes('--documents'), '--rejoin requires --documents')
  assert.ok(!args.includes('--restart-client') || (args.includes('--documents') && !args.includes('--rejoin')),
    '--restart-client requires --documents without --rejoin')
  await checkPair()
  const fixture = args.includes('--version-fixture')
  report.versions = await both('test_mod_versions')
  for (const result of report.versions) {
    assert.ok(result.identical && result.installed === 50 + Number(fixture) &&
      result.required === 49 + Number(fixture), 'Incomplete playset')
    assert.deepEqual(result.issues, fixture ? ['VersionCheck'] : [])
    assert.equal(result.synced.length, 10)
    for (const count of [result.strictRejected, result.relaxedAccepted, result.absentRejected])
      assert.equal(count, result.required, 'Build and presence checks must cover every required entry')
  }
  const scans = await Promise.allSettled([scan(host), scan(client)])
  for (const [i, result] of scans.entries()) {
    report[i === 0 ? 'host' : 'client'] = result.status === 'fulfilled' ? result.value : { error: result.reason.message }
  }
  assert.ok(report.host.done && report.client.done, 'Playset scan failed')
  report.differences = compare(report.host, report.client)
  assert.ok(report.host.checked > 0)
  assert.equal(report.host.missing, 0, 'Missing prefabs in playset')
  assert.equal(report.host.unresolved, 0, 'Unresolvable prefab keys, see examples')
  if (fixture) {
    assert.deepEqual(report.differences, ['code/VersionCheck'])
    assert.equal(report.host.code.find(m => m.name === 'VersionCheck').version, '1.0.0.0')
    assert.equal(report.client.code.find(m => m.name === 'VersionCheck').version, '2.0.0.0')
  } else assert.equal(report.differences.length, 0, 'Playsets differ')
  if (args.includes('--curve')) await curveTest()
  if (args.includes('--traffic')) await traffic()
  if (args.includes('--children')) await children()
  if (args.includes('--documents')) await documents(args.includes('--rejoin'), args.includes('--restart-client'))
  if (args.includes('--paths')) await paths()
  if (args.includes('--properties')) await properties(args.includes('--gesture'))
  if (args.includes('--curve')) {
    // curveTest starts at revision zero. Every successful edit below it adds one.
    const revision = ['curve', 'traffic', 'children', 'documents', 'paths', 'properties', 'gestures']
      .reduce((sum, key) => sum + (report[key]?.length ?? 0), 0)
    const states = await settled(revision)
    const checksums = await both('checksum')
    report.final = { revision, states, checksums }
    const comparable = ({ elapsedMs, ...city }) => city
    assert.deepEqual(comparable(checksums[0]), comparable(checksums[1]), 'City state differs at end of run')
  }
  if (args.includes('--rebuilds')) await rebuilds()
  if (args.includes('--limits')) {
    await limitBends(args.includes('--drag-host') ? host : client)
  } else if (args.includes('--extreme')) {
    if (args.includes('--drag-host')) await extremeBends(host)
    else await extremeBends(client, -1)
  } else {
    if (args.includes('--drag-host')) await dragSegments(host)
    if (args.includes('--nodes')) {
      if (args.includes('--drag-host')) await dragJunctions(host)
      else await dragJunctions(client, -1)
    }
    if (args.includes('--drag-client')) await dragSegments(client, -1)
  }
  if (args.includes('--simulation')) await simulation()
  report.ok = true
}

main().catch(error => {
  report.error = error.message
  process.exitCode = 1
}).finally(() => console.log(JSON.stringify(report)))
