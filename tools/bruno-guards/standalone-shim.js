// Simule, dans le CLI Bruno 4.4.0, le « Send » isolé de l'app Bruno 4.3.0
// (src/ipc/network/index.js de l'app) : (1) mode d'exécution `standalone` au lieu de `cli` ;
// (2) bru.runner.skipRequest() SANS effet (l'app n'en tient compte que dans le Runner) : seule une
// erreur de pré-script annule l'envoi. Chargé par check.sh via `node --require`.
// BRUNO_NODE_MODULES : dossier node_modules qui contient @usebruno/cli.
Object.defineProperty(Object.prototype, '__bruno__executionMode', {
  configurable: true,
  get() {
    return undefined;
  },
  set() {
    Object.defineProperty(this, '__bruno__executionMode', {
      value: 'standalone',
      writable: true,
      enumerable: true,
      configurable: true
    });
  }
});

const bruPath = require.resolve('@usebruno/js/src/bru.js', { paths: [process.env.BRUNO_NODE_MODULES] });
const Bru = require(bruPath);

class StandaloneBru extends Bru {
  constructor(...args) {
    super(...args);
    this.runner = Object.assign({}, this.runner, {
      skipRequest: () => {
        // Ignoré, comme pour un « Send » isolé dans l'app.
      }
    });
  }
}

require.cache[bruPath].exports = StandaloneBru;
