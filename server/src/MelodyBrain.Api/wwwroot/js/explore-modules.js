// Modular Explore discovery registry.
// New discovery modules (e.g. Deep Cuts, Genre Mixes) plug in by adding
// an entry to EXPLORE_MODULES and a corresponding panel handler.
export const EXPLORE_MODULES = [
  {
    id: 'radio',
    tabAttr: 'radio',
    panelId: 'explore-panel-radio',
    title: 'Song radio',
    badge: 'Live mix',
    description: 'Search any track to build a matching mix and tune the Familiarity Mix slider between library favorites and new discoveries.',
  },
  {
    id: 'mixes',
    tabAttr: 'mixes',
    panelId: 'explore-panel-mixes',
    title: 'Personal mixes',
    badge: 'Tracklists',
    description: 'Open Discover Weekly and Daily Mixes right here, inspect every track, refresh, or save as a server playlist.',
  },
  {
    id: 'taste',
    tabAttr: 'taste',
    panelId: 'explore-panel-taste',
    title: 'Taste & history',
    badge: 'Profile',
    description: 'Review top artists, playback events, muted rules, and import ListenBrainz or Spotify history.',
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
