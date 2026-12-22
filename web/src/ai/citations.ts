// Citations are just { label, url } pairs streamed over `event: citation`; url is always an
// in-app route (navigate with it via <Link>/navigate(), never a raw <a href> reload).
export interface Citation { label: string; url: string }

/** De-dupes citations by url (the same tool/page can be cited more than once in one answer),
 *  keeping the first label seen for a given url and preserving first-seen order. */
export function dedupeCitations(citations: Citation[]): Citation[] {
  const seen = new Map<string, Citation>()
  for (const c of citations) if (!seen.has(c.url)) seen.set(c.url, c)
  return [...seen.values()]
}
