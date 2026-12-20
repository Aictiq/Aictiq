import { readonly, ref } from 'vue'

/**
 * How long the best reading is kept before a slower one may replace it, so a reading never
 * outlives the conditions it was taken in by much.
 */
export const SERVER_CLOCK_SAMPLE_TTL_MS = 5 * 60_000
/**
 * How far a new reading may disagree with the best one, beyond what their round trips
 * explain, before it proves the device's clock was changed rather than the network slow.
 */
export const SERVER_CLOCK_JUMP_MARGIN_MS = 250

/** When a request was sent: the device's wall time for the offset, a monotonic time for the round trip. */
export interface ServerClockStart {
  wall: number
  mono: number
}

/**
 * The server's time as this device can tell it, so every client counts down to the same
 * server-anchored moment however wrong its own clock is. A response carrying the server's
 * now is taken to have been stamped halfway through its request; the reading from the
 * fastest request is the least uncertain one, so it is kept. Round trips and ages are
 * measured on the monotonic clock, which a corrected device clock does not move.
 */
export function createServerClock(
  local: () => number = () => Date.now(),
  mono: () => number = () => performance.now(),
) {
  const offset = ref(0)
  let best: { roundTrip: number; at: number; offset: number } | null = null

  /** Call when the request is sent; pass the result to {@link sample} with its answer. */
  function begin(): ServerClockStart {
    return { wall: local(), mono: mono() }
  }

  /** One reading: the server's now from a response to a request sent at `started`. */
  function sample(serverNow: string, started: ServerClockStart) {
    const server = Date.parse(serverNow)
    const received = mono()
    const roundTrip = received - started.mono
    if (Number.isNaN(server) || roundTrip < 0) return
    const candidate = server - (started.wall + roundTrip / 2)
    const keep =
      best &&
      roundTrip > best.roundTrip &&
      received - best.at < SERVER_CLOCK_SAMPLE_TTL_MS &&
      // Further apart than both readings' uncertainty allows: the device clock moved.
      Math.abs(candidate - best.offset) <=
        (best.roundTrip + roundTrip) / 2 + SERVER_CLOCK_JUMP_MARGIN_MS
    if (keep) return
    best = { roundTrip, at: received, offset: candidate }
    offset.value = candidate
  }

  return {
    /** Server time minus device time, in milliseconds. */
    offset: readonly(offset),
    begin,
    sample,
    /** The server's time now, in milliseconds since the epoch. */
    now: () => local() + offset.value,
  }
}

export type ServerClock = ReturnType<typeof createServerClock>

// One server, so one offset for the whole page.
let shared = createServerClock()

export function useServerClock(): ServerClock {
  return shared
}

/** Forgets every reading; for tests, which must not depend on each other's. */
export function resetServerClock() {
  shared = createServerClock()
}
