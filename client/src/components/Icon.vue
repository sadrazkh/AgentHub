<script>
// Stroke icons on a 24 grid, drawn for this panel.
const P = {
  meter: 'M4 17a8 8 0 1 1 16 0M12 17l4.5-6',
  chart: 'M4 20V10M10 20V4M16 20v-7M22 20H2',
  users: 'M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7ZM2.5 20c0-3.6 2.9-6 6.5-6s6.5 2.4 6.5 6M16 4.4a3.5 3.5 0 0 1 0 6.3M18 14.4c2.1.8 3.5 2.8 3.5 5.6',
  group: 'M3 7a2 2 0 0 1 2-2h4l2 2.5h8a2 2 0 0 1 2 2V17a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2Z',
  limit: 'M12 3l7.5 3v5.5c0 4.5-3 7.8-7.5 9.5-4.500-1.700-7.500-5-7.500-9.500V6ZM8.500 12h7',
  device: 'M4 5h16v11H4ZM2 20h20',
  plug: 'M9 3v5M15 3v5M6 8h12v3a6 6 0 0 1-12 0ZM12 17v4',
  price: 'M12 3v18M16.500 7.500c-.6-1.500-2.300-2.300-4.500-2.300-2.500 0-4.300 1.100-4.300 3.100 0 4.500 9 2.300 9 7 0 2.100-1.900 3.400-4.600 3.400-2.500 0-4.300-1-4.900-2.800',
  settings: 'M4 7h9M19 7h1M4 17h1M11 17h9M16 4.500a2.500 2.500 0 1 1 0 5 2.500 2.500 0 0 1 0-5ZM8 14.500a2.500 2.500 0 1 1 0 5 2.500 2.500 0 0 1 0-5Z',
  audit: 'M6 3h9l4 4v14H6ZM9.500 11h6M9.500 15h6',
  home: 'M4 11l8-7 8 7v9h-5.500v-6h-5v6H4Z',
  open: 'M14 4h6v6M20 4l-9 9M18 14v6H4V6h6',
  copy: 'M9 9h11v11H9ZM15 9V4H4v11h5',
  check: 'M5 12.500l4.500 4.500L19 7',
  x: 'M6 6l12 12M18 6L6 18',
  plus: 'M12 5v14M5 12h14',
  edit: 'M4 20h4L19.500 8.500l-4-4L4 16ZM13.500 6.500l4 4',
  trash: 'M4 7h16M9 7V4h6v3M6.500 7l1 13h9l1-13M10.500 11v5M13.500 11v5',
  key: 'M8 19a4 4 0 1 0 0-8 4 4 0 0 0 0 8ZM11 12l8-8M16 7l3 3',
  refresh: 'M20 11a8 8 0 0 0-14.500-3.500L4 9M4 4v5h5M4 13a8 8 0 0 0 14.500 3.500L20 15M20 20v-5h-5',
  download: 'M12 4v11M7 10.500l5 5 5-5M4 20h16',
  warn: 'M12 4L2.500 20h19ZM12 10v4.500M12 17.300v.2',
  info: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18ZM12 11v5M12 7.800v.2',
  menu: 'M4 7h16M4 12h16M4 17h16',
  logout: 'M10 4H5v16h5M20 12H10M16.500 8.500L20 12l-3.500 3.500',
  moon: 'M20 14.500A8.500 8.500 0 1 1 9.500 4a7 7 0 0 0 10.500 10.500Z',
  down: 'M6 9l6 6 6-6',
  up: 'M6 15l6-6 6 6',
  start: 'M15 6l-6 6 6 6',
  end: 'M9 6l6 6-6 6',
  play: 'M7 5l12 7-12 7Z',
  stop: 'M6 6h12v12H6Z',
  book: 'M4 5h6a2 2 0 0 1 2 2v13a2 2 0 0 0-2-2H4ZM20 5h-6a2 2 0 0 0-2 2v13a2 2 0 0 1 2-2h6Z',
  lock: 'M5 11h14v9H5ZM8 11V8a4 4 0 0 1 8 0v3',
  eye: 'M2.500 12S6 5.500 12 5.500 21.500 12 21.500 12 18 18.500 12 18.500 2.500 12 2.500 12ZM12 14.500a2.500 2.500 0 1 0 0-5 2.500 2.500 0 0 0 0 5Z',
}
export default { props: { name: String, size: { type: Number, default: 18 } }, computed: { d() { return P[this.name] } } }
</script>
<template>
  <svg :width="size" :height="size" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path :d="d" /></svg>
</template>
