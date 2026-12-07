// Modular Explore discovery registry (Song radio and Personal mixes).
export const EXPLORE_MODULES = [
  {
    id: 'radio',
    tabAttr: 'radio',
    panelId: 'explore-panel-radio',
    title: 'Song radio',
    description: 'Search any track to build a mix and balance library favorites against new discoveries.',
  },
  {
    id: 'mixes',
    tabAttr: 'mixes',
    panelId: 'explore-panel-mixes',
    title: 'Personal mixes',
    description: 'Open Discover Weekly and Daily Mixes inline, inspect every track, or push to your server.',
  },
];

export const PERSONAL_MIX_CARDS = [
  {
    id: 'discover_weekly',
    title: 'Discover Weekly',
    scheduleKey: 'discoverWeekly',
    defaultSchedule: 'Updates Mondays at 06:00',
    description: 'A weekly set of fresh recommendations shaped by your recent listens and skipped tracks.',
    buttonLabel: 'Open Discover Weekly',
  },
  {
    id: 'daily_mix',
    title: 'Daily Mixes',
    scheduleKey: 'dailyMixes',
    defaultSchedule: 'Updates daily at 05:00',
    description: 'Clustered mixes grouping the distinct moods in your history with your Familiarity Mix split.',
    buttonLabel: 'Open Daily Mixes',
  },
];

export function describeFamiliarityMix(pct) {
  const val = Math.max(0, Math.min(100, Math.round(Number(pct ?? 50))));
  if (val === 0) return '0% (All new discoveries)';
  if (val === 100) return '100% (Only my library)';
  if (val >= 40 && val <= 60) return `${val}% (Balanced mix)`;
  if (val < 40) return `${val}% (Discovery leaning)`;
  return `${val}% (Library leaning)`;
}
