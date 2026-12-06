// Simule une version de Bruno sans req.getTags() : à charger via `node --require` avec
// `--sandbox developer` (dans ce bac à sable, `req` est l'objet natif BrunoRequest).
// BRUNO_NODE_MODULES : dossier node_modules qui contient @usebruno/cli.
const requestPath = require.resolve('@usebruno/js/src/bruno-request.js', { paths: [process.env.BRUNO_NODE_MODULES] });
delete require(requestPath).prototype.getTags;
