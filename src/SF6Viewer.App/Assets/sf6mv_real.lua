-- SF6 mod viewer "real mode": the game's own engine shows one fighter in an empty scene, from the title screen.
-- Request: reframework/data/sf6mv_request.json {id, time, scene (its folder, "esf004v00"), color (1 = first), bank, motion}
-- Another move of the same fighter: reframework/data/sf6mv_motion.json {id, bank, motion}
-- (face_bank, face_motion in both: the facial clip that goes with it.)
-- Status:  reframework/data/sf6mv_status.json. Local files only; nothing is pressed in the game.
-- Only right after the viewer started the game: a script left behind does nothing in a normal session
do local r = json.load_file("sf6mv_request.json") if not r or (os and os.time and r.time and os.time() - r.time > 1200) then return end end
local S = { id = nil, state = "idle", frame = 0, wait = 0 }
local M = {}
SF6MV = M
local V = Vector3f.new
-- (writing fails while the viewer reads the file: step() tries again)
local function saveStatus() S.unsaved = json.dump_file("sf6mv_status.json", { id = S.id, state = S.state, info = S.info, frame = S.frame }) == false end
local function status(s, extra) S.state, S.info = s, extra or "" saveStatus() end
local function comp(g, t) return g:call("getComponent(System.Type)", sdk.typeof(t)) end
local function scene() local sm = sdk.get_native_singleton("via.SceneManager") return sm and sdk.call_native_func(sm, sdk.find_type_definition("via.SceneManager"), "get_CurrentScene") end
local function findFolder(sc, name)
  local function walk(f) while f do if f:call("get_Name") == name then return f end local r = walk(f:call("get_Child")) if r then return r end f = f:call("get_Next") end end
  return walk(sc:call("get_FirstFolder"))
end
local function hideUi(sc)
  local a = sc:call("findComponents(System.Type)", sdk.typeof("via.gui.GUI"))
  if a then for _, c in pairs(a:get_elements()) do local g = c:call("get_GameObject") if g:call("get_DrawSelf") then g:call("set_DrawSelf", false) end end end
end
-- The title screen stands still, so a stray key press or its idle timer can't lead into the menus
local function freezeTitle(sc)
  -- only its logic objects: the main camera lives in the same folder
  for _, t in ipairs({ "app.menu.UIFlowTitle", "app.menu.TitleMain" }) do
    local a = sc:call("findComponents(System.Type)", sdk.typeof(t))
    if a then for _, c in pairs(a:get_elements()) do c:call("get_GameObject"):call("set_UpdateSelf", false) M.frozen = true end end
  end
end
local function light(name, pos, power)
  local o = sdk.find_type_definition("via.GameObject"):get_method("create(System.String)"):call(nil, name) if not o then return end
  o = o:add_ref()
  local l = o:call("createComponent(System.Type)", sdk.typeof("via.render.SpotLight"))
  l:call("set_Unit", 0) l:call("set_AttenuationStartDistance", 1.0)   -- as the game's own lights
  l:call("set_Enabled", true) l:call("set_Intensity", power) l:call("set_Cone", 60) l:call("set_Spread", 20)
  local t = o:call("get_Transform") t:call("set_Position", pos) t:call("lookAt(via.vec3, via.vec3)", V(0, 1, 0), V(0, 1, 0))
  M.lights[#M.lights + 1] = o
end
-- The same light for every fighter, from lights of our own: the ones a fighter brings along are for the select screen
-- or a super move, each with its own range and shadow settings
local function lights()
  for name, o in pairs(M.objs) do if name:find("Light") then o:call("set_DrawSelf", false) end end
  if M.lights then return end
  M.lights = {}
  light("sf6mv_key", V(-2, 2.6, 3), 2200) light("sf6mv_fill", V(2.5, 1.5, 3), 900)
  light("sf6mv_back1", V(1.5, 2.5, -3), 2500) light("sf6mv_back2", V(-2.2, 1.6, -2.5), 1200)
end
-- Camera: left drag turns, right drag moves, wheel zooms, middle click starts over
local cam = { yaw = 0, pitch = 0, dist = 5.4, x = 0, y = 0.9, z = 0 }
M.camera = cam
local mouse, mouseT = nil, sdk.find_type_definition("via.hid.Mouse")
local function home() cam.yaw, cam.pitch, cam.dist, cam.x, cam.y, cam.z = 0, 0, 5.4, 0, 0.9, 0 end
local function moveCamera()
  mouse = mouse or sdk.get_native_singleton("via.hid.Mouse") if not mouse then return end
  local d = sdk.call_native_func(mouse, mouseT, "get_Device") if not d then return end
  local b, q = d:call("get_Button"), d:call("get_Position")
  local inside = sdk.call_native_func(mouse, mouseT, "get_InWindowClientArea")
  if b == 0 then cam.drag = nil elseif not cam.last_b or cam.last_b == 0 then cam.drag = inside end
  cam.last_b = b
  if q and cam.px and cam.drag then
    local dx, dy = q.x - cam.px, q.y - cam.py
    if b & 4 ~= 0 then home()
    elseif b & 2 ~= 0 then
      local k, sa, ca, sp, cp = cam.dist * 0.00068, math.sin(cam.yaw), math.cos(cam.yaw), math.sin(cam.pitch), math.cos(cam.pitch)
      cam.x = cam.x - dx * k * ca - dy * k * sa * sp cam.y = cam.y + dy * k * cp cam.z = cam.z + dx * k * sa - dy * k * ca * sp
      cam.x, cam.y, cam.z = math.max(-3, math.min(3, cam.x)), math.max(-0.5, math.min(3, cam.y)), math.max(-3, math.min(3, cam.z))
    elseif b & 1 ~= 0 then cam.yaw = cam.yaw - dx * 0.008 cam.pitch = math.max(-1.45, math.min(1.45, cam.pitch + dy * 0.006)) end
  end
  if q then cam.px, cam.py = q.x, q.y end
  local w = d:call("get_WheelDelta")
  if inside and w and w ~= 0 then cam.dist = math.max(0.35, math.min(12, cam.dist * (w > 0 and 0.88 or 1.136))) end
end
-- Shown inside the viewer: its camera is this one's
local function followViewer()
  local v = json.load_file("sf6mv_camera.json")
  if v and v.fov then cam.yaw, cam.pitch, cam.dist, cam.x, cam.y, cam.z, cam.fov, cam.viewer = v.yaw, v.pitch, v.dist, v.x, v.y, v.z, v.fov, true end
  return cam.viewer
end
local function placeCamera()
  local c = sdk.get_primary_camera() if not c then return end
  local cy, sy, cp, sp = math.cos(cam.yaw / 2), math.sin(cam.yaw / 2), math.cos(-cam.pitch / 2), math.sin(-cam.pitch / 2)
  -- the title's camera has no tone mapping; without it hair and see-through cloth stay grainy
  local g, t = c:call("get_GameObject"), sdk.typeof("via.render.ToneMapping")
  if cam.tone ~= g:get_address() then cam.tone = g:get_address() if not g:call("getComponent(System.Type)", t) then g:call("createComponent(System.Type)", t) end end
  c:call("set_FOV", cam.fov or 40.0) c:call("set_NearClipPlane", 0.05)
  local t = c:call("get_GameObject"):call("get_Transform")
  local flat = math.cos(cam.pitch) * cam.dist
  t:call("set_Position", V(cam.x + math.sin(cam.yaw) * flat, cam.y + math.sin(cam.pitch) * cam.dist, cam.z + math.cos(cam.yaw) * flat))
  t:call("set_Rotation", Quaternion.new(cy * cp, cy * sp, sy * cp, -sy * sp))
end
local function clear()
  if M.go then pcall(function() M.go:call("destroy", M.go) end) end
  if M.folder then pcall(function() M.folder:call("deactivate") end) end
  -- let go of everything, so the engine unloads the files and reads them again next time
  for _, k in ipairs({ "set", "bank" }) do if M[k] then pcall(function() M[k]:release() end) end end
  for _, b in ipairs(M.faceBanks or {}) do pcall(function() b:release() end) end M.faceBanks, M.face = nil, nil
  M.go, M.folder, M.set, M.mo, M.bank, M.objs, M.parts = nil, nil, nil, nil, nil, nil, nil
  collectgarbage()
end
local function spawn(r, sc)
  local folderPath = M.folder:call("get_Path") local holder
  for _, c in pairs(sc:call("findComponents(System.Type)", sdk.typeof("app.battle.assets.FighterVisualHolder")):get_elements()) do
    local f = c:call("get_GameObject"):call("get_Folder") if f and f:call("get_Path") == folderPath then holder = c end end
  if not holder then return false end
  M.set = holder:get_field("_Setting"):add_ref()
  local pf = M.set:get_field("fighterPrefab") pf:call("set_Standby", true) if not pf:call("get_Ready") then return false end
  local go = pf:call("instantiate(via.vec3)", V(0, 0, 0)) if not go then error("the fighter prefab gave no object") end
  M.go = go:add_ref() M.objs = {}
  local function walk(t) while t do local o = t:call("get_GameObject") M.objs[o:call("get_Name")] = o walk(t:call("get_Child")) t = t:call("get_Next") end end
  walk(go:call("get_Transform"):call("get_Child"))
  local pb = comp(go, "app.PlayerBehavior") M.parts = {} local notes = {}
  local base = go:call("get_Name")
  for _, e in pairs(M.set:get_field("partsDatas"):get_elements()) do
    local ty = e:get_field("type") local g = M.objs[string.format("%s_%02d", base, ty)]
    if g then
      M.parts[ty] = g local m = comp(g, "via.render.Mesh")
      m:call("setMesh(via.render.MeshResourceHolder)", e:get_field("mesh")) m:call("set_Material(via.render.MeshMaterialResourceHolder)", e:get_field("material"))
      for _, x in ipairs({ { "SetupJointConstraints", "jointConstraintsData" }, { "SetupChainDatas", "chainData" }, { "SetupAOGeometryData", "aoGeometryData" }, { "SetupHavokClothData", "havokClothData" } }) do
        local d = e:get_field(x[2]) if d then local ok = pcall(function() pb:call(x[1], g, ty, d) end) notes[#notes + 1] = ty .. ":" .. x[2] .. "=" .. tostring(ok) end end
    else notes[#notes + 1] = "no object for part " .. ty end end
  local cc = comp(go, "app.PlayerColorController")
  cc:call("SetColorData", M.set:get_field("costumeColorVariation")) cc:call("SetObjectReference", M.parts[0], M.parts[2], M.parts[1], M.parts[0]) cc:call("SetColor", (r.color or 1) - 1)
  M.mo = comp(go, "via.motion.Motion") M.bank = sdk.create_instance("via.motion.DynamicMotionBank"):add_ref()
  M.bank:call("set_MotionBank", M.set:get_field("motionBank")) M.mo:call("setDynamicMotionBankCount", 1) M.mo:call("setDynamicMotionBank", 0, M.bank)
  -- the face has its own clips (battle, win / lose), in banks of its own
  local head, fb = M.parts[1], M.set:get_field("motionBank_faces")
  if head and fb then
    M.face, M.faceBanks = comp(head, "via.motion.Motion"), {}
    if M.face then
      local all = {} for _, x in pairs(fb:get_elements()) do if x then all[#all + 1] = x end end
      M.face:call("setDynamicMotionBankCount", #all)
      for i, x in ipairs(all) do local b = sdk.create_instance("via.motion.DynamicMotionBank"):add_ref() b:call("set_MotionBank", x) M.face:call("setDynamicMotionBank", i - 1, b) M.faceBanks[i] = b end
    end
  end
  lights()
  M.notes = table.concat(notes, " ") return true
end
local function start(mo, bank, id) local l = mo:call("getLayer", 0) l:call("set_WrapMode", 2) l:call("changeMotion(System.UInt32, System.UInt32, System.Single)", bank, id, 0.0) end
local function play(r)
  start(M.mo, r.bank or 0, r.motion or 0)
  if M.face and (r.face_motion or -1) >= 0 then pcall(start, M.face, r.face_bank or 0, r.face_motion) end
end
local function step()
  S.frame = S.frame + 1
  if S.unsaved then saveStatus() end
  if S.frame % 10 == 1 then local r = json.load_file("sf6mv_request.json")
    if r and r.id and r.id ~= S.id then local again = M.folder ~= nil S.id = r.id M.req = r clear() S.wait = S.frame + (again and 60 or 0) status("waiting") end
    local m = json.load_file("sf6mv_motion.json")
    if m and m.id and m.id ~= S.mid then if S.state == "shown" then S.mid = m.id play(m) elseif S.state == "idle" then S.mid = m.id end end
  end
  if S.state == "idle" or S.state == "error" then return end
  local sc = scene() if not sc then return end
  if S.frame % 5 == 0 then hideUi(sc) if not M.frozen then freezeTitle(sc) end end
  if not followViewer() then moveCamera() end placeCamera()
  if S.frame < S.wait then return end
  if S.state == "waiting" then
    -- the shared data is in from about a second after the first picture; the logos and the title aren't waited for
    if not M.ready then local res = findFolder(sc, "resident") if not (res and res:call("get_Active")) then return end M.ready = true end
    local n = M.req.scene local f = findFolder(sc, n)
    if f then for _, x in ipairs({ "common", "esfcmn000" }) do local c = findFolder(sc, x) if c then c:call("activate()") end end
      local par = f:call("get_Parent") if par and not par:call("get_Active") then par:call("activate()") end
      M.folder = f:add_ref() f:call("activate()") status("loading", f:call("get_Path"))
    elseif S.frame > S.wait + 3600 then status("error", "no costume " .. n) end
  elseif S.state == "loading" then
    if M.folder:call("get_Active") and spawn(M.req, sc) then S.wait = S.frame + 2 status("motion") end
  elseif S.state == "motion" then
    if M.mo:call("getActiveMotionBankCount") > 0 then S.mid = (json.load_file("sf6mv_motion.json") or {}).id play(M.req) status("shown", M.notes) end
  end
end
re.on_application_entry("UpdateBehavior", function() local ok, e = pcall(step) if not ok then status("error", tostring(e)) end end)
