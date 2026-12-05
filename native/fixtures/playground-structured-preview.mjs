import assert from "node:assert/strict";

// Offline candidate for a read-only tag suggestion tied to one admitted record.
// The response cannot supply a new tool, path, source, or second work to modify.
const schema = {
  type: "object", additionalProperties: false, required: ["work_key", "suggestion"],
  properties: { work_key: { type: "string" }, suggestion: { type: "string" } },
};
const formats = {
  responses: { text: { format: { type: "json_schema", name: "work_suggestion", schema, strict: true } } },
  messages: { output_config: { format: { type: "json_schema", schema } } },
  interactions: { response_format: { type: "text", mime_type: "application/json", schema } },
};
function preview(json, authorizedKey, completed, cancelled) {
  if (!authorizedKey || !completed || cancelled || json.length > 2048) return null;
  let v;
  try { v = JSON.parse(json); } catch { return null; }
  if (!v || Object.keys(v).length !== 2 || v.work_key !== authorizedKey ||
      typeof v.suggestion !== "string" || !v.suggestion.trim() || v.suggestion.length > 120) return null;
  return { displayedText: v.suggestion };
}
const candidate = JSON.stringify({ work_key: "work-demo", suggestion: "音乐" });
assert.deepEqual(preview(candidate, "work-demo", true, false), { displayedText: "音乐" });
for (const [body, key, completed, cancelled] of [
  [candidate, "", true, false], [candidate, "another", true, false],
  [candidate, "work-demo", false, false], [candidate, "work-demo", true, true],
  [candidate.slice(0, -2), "work-demo", true, false],
  [JSON.stringify({ work_key: "work-demo", suggestion: "音乐", write: true }), "work-demo", true, false],
  [JSON.stringify({ work_key: "work-demo", suggestion: 1 }), "work-demo", true, false],
]) assert.equal(preview(body, key, completed, cancelled), null);
console.log(JSON.stringify({ envelopes: Object.keys(formats), accepted: 1, rejected: 7, network: 0, libraryWrites: 0 }));
