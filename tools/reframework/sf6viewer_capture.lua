-- SF6 Mod & Costume Viewer: physics capture
-- Records the world position and rotation of every joint of the fighters (body, hair, cloth) each frame, so the
-- viewer's hair / cloth physics can be compared with the game's. Use it in offline Training mode only.
-- Files go to: <game folder>\reframework\data\sf6viewer_capture\
-- Read only: this script never changes the game.

local MAX_SECONDS = 10
local COUNTDOWN = 3.0
local CHUNK_FRAMES = 60

local state = "idle"          -- idle / countdown / recording
local status = "Ready"
local countdown_end = 0
local objects = {}            -- { name, joints = { joint objects }, names = { strings } }
local frame = 0
local start_clock = 0
local take = ""            -- date and time of the recording, so takes from other sessions are never overwritten
local chunk = {}
local chunk_index = 0
local last_frame_clock = -1

local function get_scene()
    local sm = sdk.get_native_singleton("via.SceneManager")
    local smt = sdk.find_type_definition("via.SceneManager")
    if sm == nil or smt == nil then return nil end
    return sdk.call_native_func(sm, smt, "get_CurrentScene")
end

local function elements(arr)
    if arr == nil then return {} end
    local ok, list = pcall(function() return arr:get_elements() end)
    if ok and list ~= nil then return list end
    local out = {}
    local ok2, n = pcall(function() return arr:call("get_Length") end)
    if ok2 and n ~= nil then
        for i = 0, n - 1 do out[#out + 1] = arr:call("GetValue", i) end
    end
    return out
end

-- Every transform with joints: { transform, name, joints }
local function list_skeletons(min_joints)
    local result = {}
    local scene = get_scene()
    if scene == nil then return result end
    local tfs = scene:call("findComponents(System.Type)", sdk.typeof("via.Transform"))
    for _, t in ipairs(elements(tfs)) do
        local ok, info = pcall(function()
            local go = t:call("get_GameObject")
            local name = go and go:call("get_Name") or "?"
            local joints = elements(t:call("get_Joints"))
            return { transform = t, name = tostring(name), joints = joints }
        end)
        if ok and info ~= nil and #info.joints >= min_joints then result[#result + 1] = info end
    end
    return result
end

local function write_file(name, text)
    fs.write("sf6viewer_capture/" .. name, text)
end

local function f5(v) return string.format("%.5f", v) end

-- Diagnostic: names and joint counts of everything with a skeleton (tells which objects are the fighters)
local function dump_objects()
    local lines = { "# objects with joints (name, joint count, first joints)" }
    for _, info in ipairs(list_skeletons(5)) do
        local first = {}
        for i = 1, math.min(12, #info.joints) do
            local ok, n = pcall(function() return info.joints[i]:call("get_Name") end)
            first[#first + 1] = ok and tostring(n) or "?"
        end
        lines[#lines + 1] = info.name .. "\t" .. #info.joints .. "\t" .. table.concat(first, ",")
    end
    write_file("objects.txt", table.concat(lines, "\n") .. "\n")
    status = "Saved " .. (#lines - 1) .. " objects to reframework\\data\\sf6viewer_capture\\objects.txt"
end

local function flush_chunk()
    if #chunk == 0 then return end
    chunk_index = chunk_index + 1
    write_file(string.format("take_%s_part%03d.txt", take, chunk_index), table.concat(chunk, "\n") .. "\n")
    chunk = {}
end

local function stop(reason)
    flush_chunk()
    state = "idle"
    status = string.format("Saved take %s: %d frames (%s)", take, frame, reason)
    objects = {}
end

local function begin_recording()
    objects = {}
    for _, info in ipairs(list_skeletons(20)) do
        if string.find(string.lower(info.name), "esf%d%d%d") then
            local names = {}
            for i, j in ipairs(info.joints) do
                local ok, n = pcall(function() return j:call("get_Name") end)
                names[i] = ok and tostring(n) or ("joint" .. i)
            end
            objects[#objects + 1] = { name = info.name, joints = info.joints, names = names, transform = info.transform }
        end
    end
    if #objects == 0 then
        state = "idle"
        status = "No fighter (esf###) objects found. Click 'List objects' and send the file."
        return
    end
    take = os.date("%Y%m%d_%H%M%S")
    chunk_index = 0
    frame = 0
    last_frame_clock = -1
    local header = { "# SF6Viewer capture v1", "# frame line: F <frame> <seconds>",
                     "# pose line: P <object> then x y z qx qy qz qw (world) for every joint, in J order" }
    for oi, o in ipairs(objects) do
        header[#header + 1] = string.format("O %d %s %d", oi, o.name, #o.joints)
        for ji, n in ipairs(o.names) do header[#header + 1] = string.format("J %d %d %s", oi, ji, n) end
    end
    write_file(string.format("take_%s_header.txt", take), table.concat(header, "\n") .. "\n")
    chunk = {}
    start_clock = os.clock()
    state = "recording"
end

local function record_frame()
    local now = os.clock() - start_clock
    frame = frame + 1
    chunk[#chunk + 1] = "F " .. frame .. " " .. f5(now)
    for oi, o in ipairs(objects) do
        local ok, line = pcall(function()
            local parts = { "P", tostring(oi) }
            for _, j in ipairs(o.joints) do
                local p = j:call("get_Position")
                local q = j:call("get_Rotation")
                parts[#parts + 1] = f5(p.x); parts[#parts + 1] = f5(p.y); parts[#parts + 1] = f5(p.z)
                parts[#parts + 1] = f5(q.x); parts[#parts + 1] = f5(q.y); parts[#parts + 1] = f5(q.z); parts[#parts + 1] = f5(q.w)
            end
            return table.concat(parts, " ")
        end)
        if not ok then stop("a fighter disappeared, e.g. round reset"); return end
        chunk[#chunk + 1] = line
    end
    if frame % CHUNK_FRAMES == 0 then flush_chunk() end
    if now >= MAX_SECONDS then stop("time up") end
end

-- After the game's update (animation + physics) and before drawing: the pose the player sees
re.on_application_entry("BeginRendering", function()
    if state == "countdown" and os.clock() >= countdown_end then begin_recording()
    elseif state == "recording" then record_frame() end
end)

re.on_draw_ui(function()
    if imgui.tree_node("SF6 Viewer physics capture") then
        imgui.text("Training mode only. Press Start, close this menu (Insert),")
        imgui.text("then move for " .. MAX_SECONDS .. " seconds: walk, jump, dash, specials.")
        if state == "idle" then
            if imgui.button("Start recording (" .. COUNTDOWN .. " s countdown)") then
                state = "countdown"
                countdown_end = os.clock() + COUNTDOWN
                status = "Countdown..."
            end
        else
            if imgui.button("Stop and save") then
                if state == "recording" then stop("stopped") else state = "idle"; status = "Cancelled" end
            end
        end
        imgui.same_line()
        if imgui.button("List objects") then pcall(dump_objects) end
        imgui.text(status)
        imgui.tree_pop()
    end
end)

-- On-screen hint while recording (the menu is closed then)
re.on_frame(function()
    if state == "idle" then return end
    pcall(function()
        local text = state == "countdown"
            and string.format("SF6 Viewer capture starts in %.1f", countdown_end - os.clock())
            or string.format("SF6 Viewer capture REC %.1f / %d s", os.clock() - start_clock, MAX_SECONDS)
        draw.text(text, 40, 40, 0xFF4040FF)
    end)
end)
