import '@testing-library/jest-dom/vitest'
import { cleanup, configure } from '@testing-library/react'
import { afterEach, vi } from 'vitest'

// findBy* et waitFor attendent 1 s par défaut : trop court sur le runner CI (1 processeur), où la suite complète tourne en
// parallèle et où un rendu peut prendre plus d'une seconde. Un test qui réussit n'attend pas plus longtemps.
configure({ asyncUtilTimeout: 5000 })

// jsdom n'implémente pas ces API de navigateur : de simples doublures suffisent aux composants testés.
class NoopObserver { observe() {} unobserve() {} disconnect() {} takeRecords() { return [] } }
vi.stubGlobal('ResizeObserver', NoopObserver)
vi.stubGlobal('IntersectionObserver', NoopObserver)
Object.defineProperty(window, 'matchMedia', {
  writable: true,
  value: (query: string) => ({
    matches: false, media: query, onchange: null,
    addEventListener() {}, removeEventListener() {}, addListener() {}, removeListener() {}, dispatchEvent: () => false,
  }),
})
Element.prototype.scrollIntoView = () => {}
Element.prototype.scrollTo = () => {}
window.scrollTo = () => {}

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  localStorage.clear()
  // unstubAllGlobals a retiré les doublures : on les remet pour le test suivant.
  vi.stubGlobal('ResizeObserver', NoopObserver)
  vi.stubGlobal('IntersectionObserver', NoopObserver)
})
