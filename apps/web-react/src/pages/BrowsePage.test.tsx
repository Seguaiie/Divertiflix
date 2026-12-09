import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it } from 'vitest'
import { makeTitle, mockApi, PROFILE_ID, renderApp, signIn } from '../test/utils'
import { RequestDialog } from '../components/RequestDialog'
import { BrowsePage } from './BrowsePage'

beforeEach(() => signIn())

const vinland = makeTitle({ id: '22222222-2222-4222-8222-222222222222', name: 'Vinland Saga', kind: 'Series', genre: 'Animation', year: 2019 })
const dune = makeTitle({ id: '33333333-3333-4333-8333-333333333333', name: 'Dune', kind: 'Movie', genre: 'Science-fiction' })

/** Faux catalogue : chaque titre n'est rendu que pour son type, comme le filtre `kind` de l'API. */
function catalogue() {
  return mockApi({
    [`/api/profiles/${PROFILE_ID}/watchlist`]: [],
    '/api/requests/mine': [],
    '/api/titles/genres': ({ url }: { url: URL }) =>
      url.searchParams.get('kind') === 'Series' ? [{ genre: 'Animation', count: 1 }] : [{ genre: 'Science-fiction', count: 1 }],
    '/api/titles': ({ url }: { url: URL }) => {
      const kind = url.searchParams.get('kind')
      const q = url.searchParams.get('q')?.toLowerCase()
      const items = [vinland, dune].filter(t => t.kind === kind && (!q || t.name.toLowerCase().includes(q)))
      return { items, total: items.length, page: 1, pageSize: 24 }
    },
    'POST /api/requests': { id: '44444444-4444-4444-8444-444444444444' },
  })
}

describe('BrowsePage : onglet Séries', () => {
  it('liste seulement les séries, avec ses genres, comme l\'onglet Films pour les films', async () => {
    const api = catalogue()
    renderApp(<BrowsePage kind="Series" />, { route: '/series' })

    expect(await screen.findByRole('heading', { level: 1, name: 'Séries' })).toBeInTheDocument()
    expect(await screen.findByText('Vinland Saga')).toBeInTheDocument()
    expect(screen.queryByText('Dune')).not.toBeInTheDocument()
    expect(within(screen.getByRole('group', { name: 'Genres' })).getByRole('button', { name: /Animation/ })).toBeInTheDocument()
    expect(screen.getByRole('status')).toHaveTextContent('1 titre')
    expect(document.title).toContain('Séries')
    const titleCalls = api.calls.filter(c => c.path === '/api/titles')
    expect(titleCalls.length).toBeGreaterThan(0)
    expect(api.fn.mock.calls.map(([input]) => new URL(input instanceof Request ? input.url : String(input)).searchParams.get('kind')).filter(Boolean))
      .toEqual(expect.arrayContaining(['Series']))
  })

  it('les mêmes outils que Films : recherche, et demande d\'une série absente présélectionnée en « Séries »', async () => {
    const user = userEvent.setup()
    const api = catalogue()
    renderApp(<><BrowsePage kind="Series" /><RequestDialog /></>, { route: '/series' })
    await screen.findByText('Vinland Saga')

    await user.type(screen.getByRole('searchbox', { name: 'Rechercher dans ce catalogue' }), 'Arcane')
    const ask = await screen.findByRole('button', { name: 'Demander « Arcane »' })
    await user.click(ask)

    const kind = await screen.findByRole('combobox', { name: /Type/ })
    expect(kind).toHaveValue('Series')
    expect(within(kind).getByRole('option', { name: 'Séries' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Envoyer la demande' }))
    await waitFor(() => expect(api.calls.find(c => c.method === 'POST' && c.path === '/api/requests')?.body).toMatchObject({ name: 'Arcane', kind: 'Series' }))
  })

  it('l\'onglet Films reste inchangé', async () => {
    catalogue()
    renderApp(<BrowsePage kind="Movie" />, { route: '/films' })
    expect(await screen.findByRole('heading', { level: 1, name: 'Films' })).toBeInTheDocument()
    expect(await screen.findByText('Dune')).toBeInTheDocument()
    expect(screen.queryByText('Vinland Saga')).not.toBeInTheDocument()
  })
})
