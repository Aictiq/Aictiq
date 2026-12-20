import { apiFetch } from '@/utils/api'

/** The lowest and highest score of the mood check. */
export const RETRO_MOOD_MIN = 1
export const RETRO_MOOD_MAX = 5

/**
 * A retro's mood check as the viewer sees it. No score is ever in it, not even the viewer's
 * own: `myVoteCast` only says whether they have scored.
 */
export interface RetroMood {
  enabled: boolean
  /** Scores are taken now: the check is on and the retro is in Prepare or Write. */
  open: boolean
  /** How many people have scored so far. */
  voters: number
  myVoteCast: boolean
  /** How many scores the result needs before it shows. */
  minVoters: number
  /** The team's average, once the check has closed with at least `minVoters` scores; null before. */
  average: number | null
  /** How many people gave each score, 1 to 5 in that order; null under the same rule as `average`. */
  distribution: number[] | null
}

export const getRetroMood = (slug: string, retroId: string) =>
  apiFetch<RetroMood>(`/orgs/${slug}/retros/${retroId}/mood`)

/**
 * Records the caller's score, 1 to 5, or replaces it, while the check is open. A closed check
 * is a 409 `retro-mood-closed`.
 */
export const setRetroMood = (slug: string, retroId: string, score: number) =>
  apiFetch<RetroMood>(`/orgs/${slug}/retros/${retroId}/mood`, {
    method: 'PUT',
    body: { score },
  })

/** Under the retro's key, so a `retro.changed` push (a phase move, the check turned off) refreshes it. */
export const retroMoodKey = (slug: string, retroId: string) => ['retro', slug, retroId, 'mood']

/** What each score means, lowest first. */
export const retroMoodLabels: readonly string[] = ['Rough', 'Meh', 'Okay', 'Good', 'Great']

/** "1 person has" or "N people have", for the count of scores. */
export function retroMoodVotersText(voters: number): string {
  return voters === 1 ? '1 person has' : `${voters} people have`
}
