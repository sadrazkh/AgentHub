<template><span class="spin" aria-hidden="true"></span></template>
<style scoped>
.spin { width: 15px; height: 15px; border: 2px solid currentColor; border-inline-end-color: transparent; border-radius: 50%; animation: s .8s linear infinite; flex: none; }
@keyframes s { to { transform: rotate(1turn); } }
</style>
