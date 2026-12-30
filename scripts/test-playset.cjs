// node scripts/test-playset.cjs --disposable-city [--curve] [--traffic] [--children] [--documents [--rejoin | --restart-client]] [--paths] [--properties [--gesture]] [--simulation]
// CS2M_TEST_FAULTS build, CS2M_TEST_DISPOSABLE=1 and two local game profiles.
// Run edits in a fresh paused Plains city with exclusive use. Keep the client
// in the foreground for the native Move It gesture.
'use strict'

const assert = require('node:assert/strict')
const net = require('node:net')
const { setTimeout: sleep } = require('node:timers/promises')
const { isDeepStrictEqual } = require('node:util')

const report = { ok: false }
const host = 47781
const client = 47782
const both = command => Promise.all([call(host, command), call(client, command)])

function call(port, command) {
  return new Promise((resolve, reject) => {
    const socket = net.createConnection({ host: '127.0.0.1', port }, () => socket.write(command + '\n'))
    let response = ''
    const fail = reason => reject(Error(port + ' ' + command + ' failed (' + reason + ')'))
    socket.setEncoding('utf8')
    socket.setTimeout(33000, () => socket.destroy(Error('timeout')))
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
  while (Date.now() < deadline) {
    const result = await call(port, 'test_playset')
    if (result.done) return result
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
  let idle = 0, states
  while (Date.now() < deadline) {
    states = await both('sync_status')
    for (const state of states) {
      assert.equal(state.failedRevision, 0, state.failure || 'Failed replay')
      assert.ok(state.received <= revision, 'Unexpected concurrent edit')
    }
    if (states.every(s => !s.hasGap && !s.busy && !s.incoming && !s.outbox &&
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

function compareCurve(actual, expected) {
  assert.equal(actual.length, 12)
  assert.equal(expected.length, 12)
  for (let i = 0; i < 12; i++) {
    assert.ok(Number.isFinite(actual[i]) && Math.abs(actual[i] - expected[i]) <= 0.02,
      'Unexpected Bezier coordinate ' + i)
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
    ['--disposable-city', '--curve', '--properties', '--gesture', '--traffic', '--paths', '--documents', '--rejoin', '--restart-client', '--children', '--simulation', '--version-fixture'].includes(a)),
    'Usage: node scripts/test-playset.cjs --disposable-city [--curve] [--properties [--gesture]] [--traffic] [--documents [--rejoin | --restart-client]] [--paths] [--children] [--simulation] [--version-fixture]')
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
  if (args.includes('--simulation')) await simulation()
  report.ok = true
}

main().catch(error => {
  report.error = error.message
  process.exitCode = 1
}).finally(() => console.log(JSON.stringify(report)))
