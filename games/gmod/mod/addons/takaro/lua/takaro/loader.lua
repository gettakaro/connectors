-- GMod's include() runs a file again on every call. The connector's files share values (json.null, the array mark), so
-- each one is loaded once per Lua state.
local loaded = {}
function TakaroInclude(path)
	if loaded[path] == nil then loaded[path] = include(path) end
	return loaded[path]
end
