# Grafo del codebase (Graphify)

Generado el 2026-12-26 con Graphify (`graphify update . --no-cluster`,
extracción AST local, sin LLM): **2.237 nodos y 5.547 aristas** sobre 129
archivos de código (C#, C del driver, scripts).

- `graph.json` (2,6 MB): el grafo consultable. No editar a mano.
- Regenerar tras cambios grandes de código:
  `~/workspace/tools/graphify-venv/bin/graphify update . --no-cluster`
  y copiar `graphify-out/graph.json` aquí. La carpeta `graphify-out/` de
  trabajo no se versiona (está en .gitignore).
- Consultas útiles: `graphify query "<pregunta>" --graph docs/graphify/graph.json`,
  `graphify god-nodes`, `graphify explain "<nodo>"`, `graphify affected "<nodo>"`.
