import type { EChartsOption } from 'echarts'
import type { BurndownDay, CumulativeFlowDay, CyclePoint, ThroughputPoint } from '@/api/analytics'

const colours = ['#2563eb', '#7c3aed', '#0891b2', '#d97706', '#dc2626', '#16a34a']
const base = (): EChartsOption => ({
  color: colours,
  textStyle: { fontFamily: 'Instrument Sans, sans-serif' },
  tooltip: { trigger: 'axis' },
  grid: { left: 42, right: 18, top: 24, bottom: 36 },
})
/**
 * Each point is where the day before it ended, so the last one (the sprint's exclusive end
 * date) closes the sprint and is labelled End. Scope is a wide, pale band under the
 * remaining line, so both stay visible where they meet (in points nothing burns until an
 * item is done). It is drawn only over the days with a measured remaining value, not flat
 * into days that have not happened or before the work was planned in.
 */
export const burndownOption = (days: BurndownDay[]): EChartsOption => {
  const measured = days.flatMap((day, index) => (day.remaining !== null ? [index] : []))
  const first = measured[0] ?? -1
  const last = measured[measured.length - 1] ?? -1
  return {
    ...base(),
    legend: { bottom: 0 },
    grid: { left: 42, right: 18, top: 24, bottom: 56 },
    xAxis: {
      type: 'category',
      data: days.map((day, index) =>
        index === days.length - 1 && index > 0 ? 'End' : day.day.slice(5),
      ),
    },
    yAxis: { type: 'value', min: 0 },
    series: [
      {
        name: 'Remaining',
        type: 'line',
        z: 3,
        data: days.map((day) => day.remaining),
        lineStyle: { width: 2 },
        areaStyle: { opacity: 0.12 },
      },
      {
        name: 'Ideal',
        type: 'line',
        z: 2,
        color: '#64748b',
        lineStyle: { type: 'dashed', width: 1.5 },
        symbol: 'none',
        data: days.map((day) => day.idealRemaining),
      },
      {
        name: 'Scope',
        type: 'line',
        z: 1,
        color: '#d97706',
        lineStyle: { width: 7, opacity: 0.35 },
        symbol: 'none',
        data: days.map((day, index) => (index >= first && index <= last ? day.scope : null)),
      },
    ],
  }
}
/**
 * The mean completed points of each sprint and the ones before it, up to `window` sprints,
 * oldest first like the chart. The last value is the API's rollingAverageVelocity.
 */
export const rollingVelocity = (completed: number[], window: number): number[] =>
  completed.map((_, index) => {
    const slice = completed.slice(Math.max(0, index - window + 1), index + 1)
    return Math.round((slice.reduce((sum, value) => sum + value, 0) / slice.length) * 10) / 10
  })
/** Sprints oldest first. With `rollingWindow` a line of the rolling average is drawn too. */
export const velocityOption = (
  sprints: { sprintName: string; committedPoints: number; completedPoints: number }[],
  { rollingWindow }: { rollingWindow?: number } = {},
): EChartsOption => ({
  ...base(),
  legend: { bottom: 0 },
  grid: { left: 42, right: 18, top: 24, bottom: 56 },
  xAxis: { type: 'category', data: sprints.map((s) => s.sprintName) },
  yAxis: { type: 'value', min: 0 },
  series: [
    { name: 'Committed', type: 'bar', data: sprints.map((s) => s.committedPoints) },
    { name: 'Completed', type: 'bar', data: sprints.map((s) => s.completedPoints) },
    ...(rollingWindow
      ? [
          {
            name: `Average of last ${rollingWindow}`,
            type: 'line' as const,
            color: '#d97706',
            data: rollingVelocity(
              sprints.map((s) => s.completedPoints),
              rollingWindow,
            ),
          },
        ]
      : []),
  ],
})
export const cfdOption = (days: CumulativeFlowDay[]): EChartsOption => ({
  ...base(),
  legend: { bottom: 0 },
  xAxis: { type: 'category', data: days.map((day) => day.day.slice(5)) },
  yAxis: { type: 'value' },
  series: Object.keys(
    days
      .flatMap((day) => Object.keys(day.counts))
      .reduce((all, key) => ({ ...all, [key]: true }), {}),
  ).map((key) => ({
    name: key,
    type: 'line',
    stack: 'items',
    areaStyle: {},
    data: days.map((day) => day.counts[key] ?? 0),
  })),
})
export const cycleOption = (items: CyclePoint[]): EChartsOption => ({
  ...base(),
  tooltip: {
    trigger: 'item',
    formatter: (params) => {
      const data = (Array.isArray(params) ? params[0] : params)?.data as [number, number, string]
      return `${data?.[2] ?? ''}<br>Lead: ${data?.[0] ?? 0}d · Cycle: ${data?.[1] ?? 0}d`
    },
  },
  xAxis: { name: 'Lead time (days)', type: 'value', min: 0 },
  yAxis: { name: 'Cycle time (days)', type: 'value', min: 0 },
  series: [
    {
      type: 'scatter',
      symbolSize: 10,
      data: items.map((item) => [item.leadDays, item.cycleDays, item.itemKey]),
    },
  ],
})
export const throughputOption = (points: ThroughputPoint[]): EChartsOption => ({
  ...base(),
  legend: { bottom: 0 },
  xAxis: { type: 'category', data: points.map((point) => point.weekOf) },
  yAxis: { type: 'value', minInterval: 1 },
  series: [
    { name: 'Human', type: 'bar', stack: 'work', data: points.map((point) => point.humanCount) },
    { name: 'Agent', type: 'bar', stack: 'work', data: points.map((point) => point.agentCount) },
  ],
})
/** The same chart squeezed into a dashboard card: tighter margins, a smaller legend. */
export const compactOption = (option: EChartsOption): EChartsOption => ({
  ...option,
  grid: { left: 30, right: 6, top: 8, bottom: option.legend ? 40 : 20 },
  ...(option.legend
    ? { legend: { bottom: 0, itemWidth: 10, itemHeight: 8, textStyle: { fontSize: 10 } } }
    : {}),
})
export function csvDownload(name: string, rows: (string | number | null | undefined)[][]) {
  const escape = (value: string | number | null | undefined) =>
    `"${String(value ?? '').replaceAll('"', '""')}"`
  const link = document.createElement('a')
  link.href = URL.createObjectURL(
    new Blob([rows.map((row) => row.map(escape).join(',')).join('\n')], {
      type: 'text/csv;charset=utf-8',
    }),
  )
  link.download = name
  link.click()
  URL.revokeObjectURL(link.href)
}
