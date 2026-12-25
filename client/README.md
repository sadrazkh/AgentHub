# AgentHub panel

Vue 3 + Vite, plain JavaScript, Persian RTL. Follows `docs/CONTRACT.md`.

| Command | What it does |
| - | - |
| `npm run dev` | dev server, `/api` proxied to `AGENTHUB_API` (default `http://localhost:8080`) |
| `npm run dev:mock` | dev server with the in-memory API in `mock/`, no backend needed |
| `npm test` | unit tests of `src/lib` with Vitest, runs once |
| `npm run build` | writes `src/AgentHub.Web/wwwroot/app` (git-ignored), served at `/` with an SPA fallback |
| `npm run preview:mock` | the built files with the mock API, under the strict CSP |

Mock accounts are the users in `mock/data.js` with `MOCK_PASSWORD`. `admin` is the manager, `maryam` gets
`host_full`, `nima` has to change the password first.

Font: Vazirmatn (SIL OFL 1.1), bundled from the `vazirmatn` package.
