// Connected apps: the other systems PreconicAI can work with, and what each connection is for.
// An overview for everyone; connections are switched on by your company administrator when they become available.
import { useMemo, useState } from 'react'
import { Shell, PageHead } from '../components/Shell'
import { Icon } from '../components/Icon'

interface App { name: string; examples: string; icon: string; area: string; summary: string; points: string[] }

const AREAS = ['All', 'Win work', 'Bid day', 'People', 'After award', 'Documents & mail', 'Insight', 'Sign-in'] as const

const APPS: App[] = [
  {
    name: 'CRM', examples: 'Microsoft Dynamics 365 · Salesforce · HubSpot', icon: 'target', area: 'Win work',
    summary: 'Start an estimate from the opportunity your business development team already entered.',
    points: ['New projects arrive with client, address, bid date and value filled in', 'Win, loss and estimate total go back to the CRM, so sales reports stay current', 'No more typing the same project twice'],
  },
  {
    name: 'BuildingConnected', examples: 'Autodesk BuildingConnected', icon: 'users', area: 'Bid day',
    summary: 'See who you invited, who is bidding and every submitted number on the bid board.',
    points: ['Invited trade partners appear as bidders on the right trade', 'Bid status updates by itself: bidding, declined, submitted', 'Submitted proposals land in the bid inbox, ready for the proposal reader'],
  },
  {
    name: 'Team chat', examples: 'Microsoft Teams · Slack', icon: 'bell', area: 'Bid day',
    summary: 'Get the moments that matter where your team already talks.',
    points: ['A new bid posted on your project', 'A trade with fewer than three bids the day before bids are due', 'An estimate waiting for your approval'],
  },
  {
    name: 'HR and staff', examples: 'Workday and similar HR systems', icon: 'team', area: 'People',
    summary: 'Keep your people, roles and rates current in the crew plan and precon services.',
    points: ['New starters and leavers show up without anyone updating a list', 'Roles and standard rates stay in line with HR', 'Estimates already priced keep their rates until you choose to update them'],
  },
  {
    name: 'Construction management', examples: 'Procore', icon: 'build', area: 'After award',
    summary: 'Hand the awarded estimate to the operations team in one step.',
    points: ['Budget by trade, from what you carried', 'Draft subcontracts for the bidders you picked', 'Clarifications and trade packages go along with it'],
  },
  {
    name: 'Accounting', examples: 'Viewpoint Vista · Sage 300 CRE · CMiC', icon: 'receipt', area: 'Insight',
    summary: 'Learn from what jobs really cost, not only what was estimated.',
    points: ['Final costs per trade from finished projects', 'Benchmarks on the bid board show real cost per square foot', 'See how close each trade partner\u2019s final cost came to the award'],
  },
  {
    name: 'Drawings and documents', examples: 'Autodesk Construction Cloud · SharePoint', icon: 'file', area: 'Documents & mail',
    summary: 'Keep drawings, specs and addenda where they live, linked to the project.',
    points: ['Open the current drawings and specs from the project', 'Be told when a new addendum is published', 'Attach documents to trade packages without downloading and uploading'],
  },
  {
    name: 'Email and calendar', examples: 'Microsoft 365 · Outlook', icon: 'clock', area: 'Documents & mail',
    summary: 'Bid dates in your calendar, and proposals picked up straight from your bids inbox.',
    points: ['Bid due dates appear in the team calendar and move when the date changes', 'Invitations go out from your own company address', 'Proposals e-mailed to your bids inbox are matched to the right project and trade'],
  },
  {
    name: 'Reporting', examples: 'Microsoft Power BI', icon: 'chart', area: 'Insight',
    summary: 'Build your own dashboards on your pipeline, bids and trade partners.',
    points: ['Hit rate by client, project type and estimator', 'Coverage and pricing trends by trade', 'Always up to date, with no exports to run'],
  },
  {
    name: 'Company sign-in', examples: 'Microsoft Entra ID · Okta', icon: 'shield', area: 'Sign-in',
    summary: 'Sign in with your company account, and access follows your company directory.',
    points: ['One sign-in, with your company\u2019s security rules', 'New colleagues get the right access automatically', 'People who leave lose access the same day'],
  },
]

export default function Connections() {
  const [area, setArea] = useState<(typeof AREAS)[number]>('All')
  const shown = useMemo(() => APPS.filter(a => area === 'All' || a.area === area), [area])
  return <Shell title="Connected apps">
    <PageHead eyebrow="My desk" title="Connected apps"
      desc="The other systems your company uses can work together with PreconicAI, so information is entered once and stays in step. Here is what can be connected, and what each connection is for."
      noRefresh />
    <div className="conn-filter" role="tablist" aria-label="Filter by area">
      {AREAS.map(a => <button key={a} role="tab" aria-selected={area === a} className={`btn sm ${area === a ? 'on' : ''}`} aria-pressed={area === a} onClick={() => setArea(a)}>{a}</button>)}
    </div>
    <div className="conn-grid">
      {shown.map(a => <article key={a.name} className="card conn-card">
        <header>
          <span className="conn-ic"><Icon name={a.icon} /></span>
          <div style={{ minWidth: 0 }}><h3>{a.name}</h3><small>{a.examples}</small></div>
          <span className="tag n conn-status">Coming soon</span>
        </header>
        <p className="conn-sum">{a.summary}</p>
        <ul>{a.points.map(p => <li key={p}><Icon name="check" size="s" /><span>{p}</span></li>)}</ul>
        <footer><span className="tag b">{a.area}</span></footer>
      </article>)}
    </div>
    <div className="card pad conn-note">
      <Icon name="bulb" />
      <div><b>Which connection would help your team most?</b>
        <p>Connections are switched on for the whole company by your administrator once they are available. Tell your administrator or PreconicAI support which systems you use, and we will prioritise them.</p></div>
    </div>
  </Shell>
}
