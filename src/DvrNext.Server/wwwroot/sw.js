// Service worker mínimo: permite instalar o atalho do servidor na tela inicial sem guardar páginas ou dados em cache.
self.addEventListener("install", function () { self.skipWaiting(); });
self.addEventListener("activate", function (event) { event.waitUntil(self.clients.claim()); });
self.addEventListener("fetch", function () { });
