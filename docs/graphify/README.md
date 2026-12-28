# Grafo del codebase (Graphify)

El grafo se genera con Graphify (extracción AST local, sin LLM) pero
**ya no se versiona**: `graph.json` pesaba 2,6 MB, quedaba desactualizado
con cada cambio y está en `.gitignore`.

- Regenerar tras cambios grandes de código:
  `~/workspace/tools/graphify-venv/bin/graphify update . --no-cluster`
  y copiar `graphify-out/graph.json` aquí si se quiere consultar local.
  La carpeta `graphify-out/` de trabajo tampoco se versiona.
- Consultas útiles: `graphify query "<pregunta>" --graph docs/graphify/graph.json`,
  `graphify god-nodes`, `graphify explain "<nodo>"`, `graphify affected "<nodo>"`.
