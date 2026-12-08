-- Native screen drawing uses the game's Lua API. Parts adapted from Chef Shared Loader by Th3chef
-- https://github.com/Th3chef/Chef-Shared-Loader/blob/main/LICENSE
local game = rawget(_G, 'stingray') or _G
local prefix = '[HD2 native HUD] '
local info = print
local unpack_values = unpack
local fonts = {'content/fonts/fs_sinclair_medium_runtime', 'content/fonts/fallback'}
local font_material = 'content/fonts/runtime_font'
local max_canvas_items = 16000
local max_text_items = 512

local function engine(name)
    local namespace, method = name:match('^(%w+)%.([%w_]+)$')
    local container = namespace and game[namespace]
    local fallback = namespace and rawget(_G, namespace)
    return container and container[method] or fallback and fallback[method] or game[name] or rawget(_G, name)
end

local function result(ok, ...)
    if ok then return ... end
    return nil, ...
end

local function try(name, ...)
    local fn = engine(name)
    if fn == nil then return nil, 'unavailable' end
    return result(pcall(fn, ...))
end

local function finite(n)
    return type(n) == 'number' and n == n and math.abs(n) < 1000000
end

local function components(c)
    if type(c) ~= 'table' or not (finite(c[1]) and finite(c[2]) and finite(c[3])) then
        return 255, 255, 255, 255
    end
    return c[1], c[2], c[3], finite(c[4]) and c[4] or 255
end

local function color(c)
    local r, g, b, a = components(c)
    return try('Color', a, r, g, b)
end

local state = { time = 0, world = nil, elapsed = 0, serial = 0, in_mission = false,
    width = 1920, height = 1080, textures = {}, draw_count = 0, text_items = {}, text_count = 0 }

local function destroy_gui(world, gui)
    if not world or not gui then return end
    local worlds = try('Application.worlds')
    if type(worlds) ~= 'table' then return end
    for _, candidate in pairs(worlds) do
        if candidate == world then
            try('World.destroy_gui', world, gui)
            return
        end
    end
end

local function release_gui()
    destroy_gui(state.world, state.gui)
    destroy_gui(state.world, state.text_gui)
    for _, gui in pairs(state.textures) do destroy_gui(state.world, gui) end
    state.gui, state.textures, state.texture_count = nil, {}, 0
    state.text_gui, state.font, state.text_items, state.text_count = nil, nil, {}, 0
end

local function tick_world(dt)
    local world = try('Application.main_world')
    if world ~= state.world then
        release_gui()
        state.world, state.elapsed, state.serial = world, 0, state.serial + 1
        state.camera_unit, state.camera_list, state.camera_index, state.camera_retry = nil, nil, 0, 0
    end
    state.time, state.elapsed = state.time + dt, state.elapsed + dt
    local w, h = try('Application.resolution')
    if finite(w) and finite(h) and w > 0 and h > 0 then state.width, state.height = w, h end
    local levels = world and state.elapsed >= 0.35 and try('World.num_levels', world)
    state.in_mission = type(levels) == 'number' and levels > 10
    state.draw_count, state.text_count, state.font_checked = 0, 0, false
    return state.in_mission
end

local function gui()
    if not state.in_mission then return end
    if not state.gui then
        state.gui = try('World.create_screen_gui', state.world, 'immediate',
            'material', 'core/performance_hud/debug', 'material', 'core/performance_hud/gui')
    end
    if not state.gui then
        if not state.gui_warning then info(prefix .. 'game screen GUI unavailable') end
        state.gui_warning = true
        return
    end
    if state.draw_count >= max_canvas_items then return end
    state.draw_count = state.draw_count + 1
    return state.gui
end

local function rect(x, y, w, h, c, layer)
    if not (finite(x) and finite(y) and finite(w) and finite(h)) or w <= 0 or h <= 0 then return end
    local g = gui()
    if not g then return end
    local pos, size, tint = try('Vector3', x, y, layer or 900), try('Vector2', w, h), color(c)
    if pos and size and tint then try('Gui.rect', g, pos, size, tint) end
end

local function triangle(x, y, x2, y2, x3, y3, c, layer)
    if not (finite(x) and finite(y) and finite(x2) and finite(y2) and finite(x3) and finite(y3)) then return end
    local g = gui()
    if not g then return end
    local a, b, d = try('Vector3', x, 0, y), try('Vector3', x2, 0, y2), try('Vector3', x3, 0, y3)
    local tint = color(c)
    if a and b and d and tint then try('Gui.triangle', g, a, b, d, layer or 900, tint) end
end

local function line(x, y, x2, y2, width, c, layer)
    if not (finite(x) and finite(y) and finite(x2) and finite(y2) and finite(width)) then return end
    local dx, dy = x2 - x, y2 - y
    local length = math.sqrt(dx * dx + dy * dy)
    if length == 0 or width <= 0 then return end
    local ox, oy = -dy * width / (2 * length), dx * width / (2 * length)
    triangle(x + ox, y + oy, x - ox, y - oy, x2 + ox, y2 + oy, c, layer)
    triangle(x - ox, y - oy, x2 - ox, y2 - oy, x2 + ox, y2 + oy, c, layer)
end

local function arc(x, y, inner, outer, start, stop, c, layer, segments)
    if not (finite(x) and finite(y) and finite(inner) and finite(outer) and finite(start) and finite(stop))
        or outer <= 0 or inner < 0 or inner > outer then return end
    segments = finite(segments) and math.max(3, math.min(64, math.floor(segments))) or 24
    for i = 0, segments - 1 do
        local a, b = start + (stop - start) * i / segments, start + (stop - start) * (i + 1) / segments
        local ca, sa, cb, sb = math.cos(a), math.sin(a), math.cos(b), math.sin(b)
        local ax, ay = x + outer * ca, y + outer * sa
        local bx, by = x + outer * cb, y + outer * sb
        local cx, cy = x + inner * ca, y + inner * sa
        triangle(ax, ay, bx, by, cx, cy, c, layer)
        if inner > 0 then triangle(bx, by, x + inner * cb, y + inner * sb, cx, cy, c, layer) end
    end
end

local function text_surface()
    if not state.in_mission then return end
    if not state.font_checked then
        state.font_checked, state.font = true, nil
        if try('Application.can_get', 'material', font_material) == true then
            for _, font in ipairs(fonts) do
                if try('Application.can_get', 'runtime_font', font) == true then state.font = font; break end
            end
        end
    end
    if not state.font then return end
    if not state.text_gui and gui() then
        state.text_gui = try('World.create_screen_gui', state.world, 'scale', 1, 1)
    end
    return state.text_gui, state.font
end

local function text_width(value, size)
    local g, font = text_surface()
    if g and font then
        local _, _, caret = try('Gui.text_extents', g, value, font, size)
        local ok, advance = pcall(function() return caret.x end)
        if ok and finite(advance) then return advance end
    end
    return #value * size * 0.5
end

local function text(x, y, value, size, c, layer)
    if not (finite(x) and finite(y) and finite(size)) or type(value) ~= 'string'
        or #value > 1024 or size <= 0 or state.text_count >= max_text_items then return 0 end
    local g, font = text_surface()
    if not g or not font then return text_width(value, size) end
    local r, green, b, a = components(c)
    layer = layer or 900
    local index = state.text_count + 1
    local slot = state.text_items[index]
    if not slot or slot.value ~= value or slot.font ~= font or slot.size ~= size or slot.x ~= x or slot.y ~= y
        or slot.layer ~= layer or slot.r ~= r or slot.green ~= green or slot.b ~= b or slot.a ~= a then
        local pos, tint = try('Vector3', x, y, layer), try('Color', a, r, green, b)
        if not pos or not tint then return 0 end
        local id = slot and slot.id
        if id then
            local _, err = try('Gui.update_text', g, id, value, font, size, font_material, pos, tint)
            if err then return 0 end
        else
            id = try('Gui.text', g, value, font, size, font_material, pos, tint)
            if id == nil then return 0 end
        end
        slot = {id = id, value = value, font = font, size = size, x = x, y = y, layer = layer,
            r = r, green = green, b = b, a = a, width = text_width(value, size)}
        state.text_items[index] = slot
    end
    state.text_count = index
    return slot.width
end

local function trim_text()
    for i = #state.text_items, state.text_count + 1, -1 do
        try('Gui.destroy_text', state.text_gui, state.text_items[i].id)
        state.text_items[i] = nil
    end
end

local function bitmap(resource, x, y, w, h, c, layer, u0, v0, u1, v1)
    if type(resource) ~= 'string' or not (finite(x) and finite(y) and finite(w) and finite(h))
        or w <= 0 or h <= 0 or #resource ~= 16 or not resource:match('^%x+$') then return false end
    if not gui() then return false end
    local id = try('IdString64.from_hex', resource)
    local material = try('IdString64.from_hex', 'e2d6ed90906c1e8b')
    if not id or not material or try('Application.can_get', 'texture', id) ~= true
        or try('Application.can_get', 'material', material) ~= true then return false end
    local surface = state.textures[resource]
    if not surface then
        if state.texture_count and state.texture_count >= 128 then return false end
        surface = try('World.create_screen_gui', state.world, 'immediate')
        if not surface then return false end
        local handle = try('Gui.material', surface, material)
        local slot = try('IdString64.from_hex', '3aa8b87e00000000')
        local err
        if handle and slot then
            local _
            _, err = try('Material.set_texture', handle, slot, id)
        end
        if not handle or not slot or err then
            destroy_gui(state.world, surface)
            return false
        end
        state.textures[resource], state.texture_count = surface, (state.texture_count or 0) + 1
    end
    local pos, size, tint = try('Vector3', x, y, layer or 900), try('Vector2', w, h), color(c)
    if not pos or not size or not tint then return false end
    local _, err
    if finite(u0) and finite(v0) and finite(u1) and finite(v1) then
        local uv0, uv1 = try('Vector2', u0, v0), try('Vector2', u1, v1)
        if not uv0 or not uv1 then return false end
        _, err = try('Gui.bitmap_uv', surface, material, uv0, uv1, pos, size, tint)
    else
        _, err = try('Gui.bitmap', surface, material, pos, size, tint)
    end
    return err == nil
end

local readable = {
    Application = {'build_identifier', 'can_get', 'main_world', 'resolution', 'worlds'},
    World = {'num_levels', 'num_units', 'units_by_resource'},
    Network = {'game_session', 'object_info', 'peer_id', 'ping'},
    GameSession = {'game_object_exists', 'game_object_field', 'game_object_is_type', 'game_session_host',
        'in_session', 'objects_owned_by', 'peers', 'unit_synchronizer'},
    Unit = {'animation_find_constraint_target', 'animation_get_constraint_target',
        'animation_find_variable', 'animation_get_state', 'animation_get_variable',
        'animation_has_variable', 'box', 'debug_name', 'has_animation_state_machine', 'has_node',
        'node', 'num_scene_graph_items', 'world_pose', 'world_position', 'world_rotation'},
    Matrix4x4 = {'to_elements', 'translation', 'x', 'y', 'z'},
    Quaternion = {'forward', 'right', 'to_elements', 'up'},
    Vector3 = {'to_elements'},
    IdString64 = {'from_hex'},
    Mouse = {'axis', 'axis_index', 'button', 'button_index'},
    Keyboard = {'button_index', 'button', 'pressed'},
    Camera = {'world_to_screen', 'world_pose', 'vertical_fov'},
}

local function read_api()
    local tables = {}
    for namespace, names in pairs(readable) do
        local selected = {}
        for _, name in ipairs(names) do
            local qualified = namespace .. '.' .. name
            if engine(qualified) then selected[name] = function(...) return try(qualified, ...) end end
        end
        tables[namespace] = selected
    end
    return tables
end

local function camera()
    if not state.in_mission then return end
    if state.camera_unit and try('Unit.alive', state.camera_unit) == true then
        local cam = try('Unit.camera', state.camera_unit, 1)
        if cam then return cam end
    end
    if not state.camera_list then
        if state.time < (state.camera_retry or 0) then return end
        state.camera_list, state.camera_index = try('World.units', state.world), 0
        state.camera_retry = state.time + 1
        if type(state.camera_list) ~= 'table' then state.camera_list = nil; return end
    end
    if state.camera_scan_at == state.time then return end
    state.camera_scan_at = state.time
    local units = state.camera_list
    local last = math.min(#units, state.camera_index + 200)
    for i = state.camera_index + 1, last do
        local unit = units[i]
        local count = unit and try('Unit.alive', unit) == true and try('Unit.num_cameras', unit)
        if type(count) == 'number' and count > 0 then
            local cam = try('Unit.camera', unit, 1)
            if cam then state.camera_unit, state.camera_list = unit, nil; return cam end
        end
    end
    state.camera_index = last
    if last == #units then state.camera_list = nil end
end

local function camera_info(camera_handle)
    camera_handle = camera_handle or camera()
    if not camera_handle then return end
    local eye = try('Camera.world_position', camera_handle)
    local rotation = try('Camera.world_rotation', camera_handle)
    local forward = rotation and try('Quaternion.forward', rotation)
    if not eye or not forward then return end
    local x, y, z = try('Vector3.to_elements', eye)
    local fx, fy, fz = try('Vector3.to_elements', forward)
    if not (x and y and z and fx and fy and fz) then return end
    return { x = x, y = y, z = z, fx = fx, fy = fy, fz = fz, yaw = math.atan2(fx, fy),
        fov = try('Camera.vertical_fov', camera_handle) }
end

local function key_index(device, name)
    if type(name) ~= 'string' or #name > 40 then return end
    local index = try(device .. '.button_index', name)
    if type(index) == 'number' and index >= 0 then return index end
end

local function key_down(device, name, pressed)
    local index = key_index(device, name)
    if not index then return false end
    local result = try(device .. (pressed and '.pressed' or '.button'), index)
    return result == true or (type(result) == 'number' and result > 0)
end

local function unit_alive(unit)
    return state.in_mission and unit ~= nil and try('Unit.alive', unit) == true
end

local function unit_node(unit, name)
    if unit_alive(unit) and type(name) == 'string' and #name <= 128 and try('Unit.has_node', unit, name) == true then
        return try('Unit.node', unit, name)
    end
end

local function unit_pose(method, unit, node)
    if not unit_alive(unit) then return end
    if type(node) == 'string' then node = unit_node(unit, node) end
    if node == nil then return end
    if not finite(node) or node % 1 ~= 0 or node < 1 then return end
    if node > 1 then
        local count = try('Unit.num_scene_graph_items', unit)
        if not finite(count) or node > count then return end
    end
    return try(method, unit, node)
end

local function unit_position(unit, node)
    local vector = unit_pose('Unit.world_position', unit, node or 1)
    if vector then return try('Vector3.to_elements', vector) end
end

-- Read only the resource kinds requested by HUDdle. One kind per frame across
-- all its watches keeps world lookups out of each widget's drawing loop.
local function new_watches()
    local watches, kinds = {}, setmetatable({}, {__mode = 'k'})
    local world_id, cursor = state.serial, 0
    local function reset(w)
        w.items, w.pending, w.next_at = {}, nil, state.time
        w.generation = w.generation + 1
    end
    local function watch(requested, every)
        if type(requested) ~= 'table' or #watches >= 32 then return end
        local w = {items = {}, active = true, generation = 0, next_at = state.time, requested = requested,
            interval = finite(every) and math.max(0.25, every) or 5}
        function w.pause() w.active, w.pending = false, nil end
        function w.resume() if not w.stopped then w.active, w.next_at = true, state.time end end
        function w.refresh() if not w.stopped then w.pending, w.next_at = nil, state.time end end
        function w.stop()
            w.active, w.stopped = false, true
            reset(w)
            for i, candidate in ipairs(watches) do
                if candidate == w then table.remove(watches, i); break end
            end
        end
        watches[#watches + 1] = w
        return w
    end
    local function tick()
        if state.serial ~= world_id then
            world_id = state.serial
            kinds = setmetatable({}, {__mode = 'k'})
            for _, w in ipairs(watches) do reset(w) end
        end
        if not state.in_mission then return end
        local count = #watches
        for _ = 1, count do
            cursor = cursor % count + 1
            local w = watches[cursor]
            if w.active and state.time >= w.next_at then
                if not w.pending then
                    local resources = {}
                    for kind, enabled in next, w.requested do
                        if enabled and type(kind) == 'string' and #kind == 16 and kind:match('^%x+$') then
                            kind = kind:lower()
                            if kind ~= '46cab355bd8d4d37' then resources[#resources + 1] = kind end
                            if #resources >= 256 then break end
                        end
                    end
                    table.sort(resources)
                    w.pending = {resources = resources, index = 1, items = {}}
                end
                local pending = w.pending
                local kind = pending.resources[pending.index]
                if kind then
                    local resource = try('IdString64.from_hex', kind)
                    local units = resource and try('World.units_by_resource', state.world, resource)
                    if type(units) == 'table' then
                        for i = 1, math.min(#units, 96) do
                            local unit = units[i]
                            local x, y, z = unit_position(unit)
                            if finite(x) and finite(y) and finite(z) then
                                pending.items[#pending.items + 1] = {unit = unit, kind = kind, x = x, y = y, z = z}
                                kinds[unit] = kind
                            end
                        end
                    end
                    pending.index = pending.index + 1
                end
                if pending.index > #pending.resources then
                    w.items, w.pending, w.next_at = pending.items, nil, state.time + w.interval
                    w.generation = w.generation + 1
                end
                return
            end
        end
    end
    local function near(x, y, z, radius, only)
        local out, seen = {}, {}
        if not (finite(x) and finite(y) and finite(z) and finite(radius)) or radius < 0 then return out end
        for _, w in ipairs(watches) do
            if w.active and (not only or only == w) then
                for _, item in ipairs(w.items) do
                    local d = (item.x - x)^2 + (item.y - y)^2 + (item.z - z)^2
                    if d <= radius^2 and not seen[item.unit] and unit_alive(item.unit) then
                        seen[item.unit] = true
                        out[#out + 1] = {unit = item.unit, kind = item.kind, x = item.x, y = item.y, z = item.z, d = math.sqrt(d)}
                    end
                end
            end
        end
        table.sort(out, function(a, b) return a.d < b.d end)
        return out
    end
    return watch, tick, near, function(unit) return unit_alive(unit) and kinds[unit] or nil end
end

local function new_chef(tables)
    local options, changes, shared = {}, {}, {}
    local watch, tick_watches, units_near, unit_kind = new_watches()
    local function call(name, ...)
        if type(name) ~= 'string' then return nil, 'unavailable' end
        local ns, method = name:match('^(%w+)%.([%w_]+)$')
        local fn = ns and tables[ns] and tables[ns][method]
        if not fn then return nil, 'unavailable' end
        return fn(...)
    end
    local function get(id, default)
        local value = options[id]
        if value == nil then return default end
        return value
    end
    local function set(id, value)
        if options[id] == value then return end
        options[id] = value
        for _, fn in ipairs(changes[id] or {}) do pcall(fn, value) end
    end
    return {
        loader_version = 'HD2ModManager', TOP = 1000,
        time = function() return state.time end,
        log = function(fmt, ...)
            local ok, line = pcall(string.format, tostring(fmt), ...)
            info(prefix .. (ok and line or tostring(fmt)))
        end,
        screen = function() return state.width, state.height end,
        call = call, call_kind = function(name, _, ...) return call(name, ...) end,
        world = function() return state.world end, world_id = function() return state.serial end,
        in_mission = function() return state.in_mission end,
        peer_id = function() return try('Network.peer_id') end, camera = camera_info,
        world_to_screen = function(x, y, z)
            if not (finite(x) and finite(y) and finite(z)) then return end
            local camera_handle = camera()
            local view = camera_handle and camera_info(camera_handle)
            if not view or (x - view.x) * view.fx + (y - view.y) * view.fy + (z - view.z) * view.fz <= 0.5 then return end
            local vector = try('Vector3', x, y, z)
            local screen = vector and try('Camera.world_to_screen', camera_handle, vector)
            if screen then
                local sx, sy = try('Vector3.to_elements', screen)
                return sx, sy
            end
        end,
        watch = watch, units_near = units_near, unit_kind = unit_kind,
        unit_alive = unit_alive, unit_node = unit_node, unit_position = unit_position,
        unit_rotation = function(unit, node)
            local rotation = unit_pose('Unit.world_rotation', unit, node or 1)
            local forward = rotation and try('Quaternion.forward', rotation)
            if not forward then return end
            local x, y, z = try('Vector3.to_elements', forward)
            if finite(x) and finite(y) and finite(z) then return x, y, z, math.atan2(x, y) end
        end,
        key_known = function(name) return key_index('Keyboard', name) ~= nil end,
        key_down = function(name) return key_down('Keyboard', name) end,
        key_pressed = function(name) return key_down('Keyboard', name, true) end,
        mouse_down = function(name) return key_down('Mouse', name) end,
        wheel = function()
            local index = try('Mouse.axis_index', 'wheel')
            local delta = type(index) == 'number' and try('Mouse.axis', index)
            return type(delta) == 'number' and delta or 0
        end,
        get = get, set = set,
        option = function(id, spec)
            if options[id] == nil then options[id] = spec.default end
            return options[id]
        end,
        on_change = function(id, fn)
            changes[id] = changes[id] or {}
            table.insert(changes[id], fn)
        end,
        share = function(name, value) shared[name] = value end,
        shared = function(name) return shared[name] end,
        color = function(r, g, b, a) return {r, g, b, a} end,
        rect = rect, triangle = triangle, bitmap = bitmap, arc = arc,
        bitmap_uv = function(resource, u0, v0, u1, v1, x, y, w, h, c, layer)
            return bitmap(resource, x, y, w, h, c, layer, u0, v0, u1, v1)
        end,
        circle = function(x, y, radius, c, layer) return arc(x, y, 0, radius, 0, 2 * math.pi, c, layer) end,
        ring = function(x, y, inner, outer, c, layer) return arc(x, y, inner, outer, 0, 2 * math.pi, c, layer) end,
        text = function(x, y, value, size, c, layer) return text(x, y, value, size * 7, c, layer) end,
        text_width = function(value, size) return text_width(tostring(value), size * 7) end,
    }, tick_watches
end

local function new_canvases()
    local canvases = {}
    local function make(options)
        local layer = options and finite(options.layer) and options.layer or 900
        local items, pending, visible, closed = {}, nil, true, false
        local cv = {}
        local function queue(draw, ...)
            if not pending or #pending >= max_canvas_items then return false end
            pending[#pending + 1] = {count = select('#', ...), draw, ...}
            return true
        end
        function cv:begin()
            if closed then return false end
            pending = {}
            return true
        end
        function cv:finish()
            if not pending then return false end
            items, pending = pending, nil
            return true
        end
        function cv:rect(x, y, w, h, c) return queue(rect, x, state.height - y - h, w, h, c, layer) end
        function cv:triangle(x, y, x2, y2, x3, y3, c)
            return queue(triangle, x, state.height - y, x2, state.height - y2, x3, state.height - y3, c, layer)
        end
        function cv:line(x, y, x2, y2, width, c)
            return queue(line, x, state.height - y, x2, state.height - y2, width, c, layer)
        end
        function cv:frame(x, y, w, h, width, c)
            self:line(x, y, x + w, y, width, c)
            self:line(x, y + h, x + w, y + h, width, c)
            self:line(x, y, x, y + h, width, c)
            return self:line(x + w, y, x + w, y + h, width, c)
        end
        function cv:circle(x, y, radius, c, opts)
            local inner = opts and finite(opts.ring) and math.max(0, radius - opts.ring) or 0
            return queue(arc, x, state.height - y, inner, radius, 0, 2 * math.pi, c, layer, opts and opts.segments)
        end
        function cv:text(value, x, y, opts)
            local size = opts and finite(opts.size) and opts.size or 12
            return queue(text, x, state.height - y - size, value, size, opts and opts.color or {255, 255, 255}, layer)
        end
        function cv:image(id, x, y, w, h, opts)
            if type(id) ~= 'string' or #id ~= 16 or not id:match('^%x+$') then return false end
            local resource = try('IdString64.from_hex', id)
            if not resource or try('Application.can_get', 'texture', resource) ~= true then return false end
            return queue(bitmap, id, x, state.height - y - h, w, h, opts and opts.color or {255, 255, 255}, layer)
        end
        function cv:clear() items, pending = {}, nil end
        function cv:screen() return {w = state.width, h = state.height, scale = 1} end
        function cv:show(value) visible = value ~= false end
        function cv:destroy() items, pending, closed, canvases[self] = {}, nil, true, nil end
        canvases[cv] = function()
            if not visible or closed then return end
            for _, item in ipairs(items) do item[1](unpack_values(item, 2, item.count + 1)) end
        end
        return cv
    end
    return {api = 1, canvas = make}, canvases
end

local function huddle_files(chef)
    local appdata = os.getenv and os.getenv('APPDATA')
    if type(appdata) ~= 'string' or appdata == '' or type(io) ~= 'table' or not io.open then return end
    local root = appdata:gsub('/', '\\'):gsub('\\+$', '') .. '\\Arrowhead\\Helldivers2'
    chef.log_directory = root
    local readable = {
        minimal_hud_dial_status = true, minimal_hud_dial_done = true, minimal_hud_dial_scan = true,
        minimal_hud_dial_pointer = true, minimal_hud_squad_seen = true, minimal_hud_settings_ask = true,
        minimal_hud_lang = true, minimal_hud_stratagems = true, minimal_hud_settings_share = true,
    }
    local writable = {
        minimal_hud_dial = true, minimal_hud_dial_cancel = true, minimal_hud_dial_wheel = true,
        minimal_hud_squad_ask = true, minimal_hud_settings_schema = true, minimal_hud_settings_state = true,
        minimal_hud_stratagems = true, minimal_hud_settings_share = true,
    }
    local handles = {}
    return {open = function(path, mode)
        if type(path) ~= 'string' or mode ~= 'r' and mode ~= 'rb' and mode ~= 'w' and mode ~= 'wb' then return end
        path = path:gsub('/', '\\')
        if path:sub(1, #root + 1):lower() ~= (root .. '\\'):lower() then return end
        local name = path:sub(#root + 2):match('^([a-z_]+)%.txt$')
        local is_read = mode:sub(1, 1) == 'r'
        if not name or not (is_read and readable[name] or not is_read and writable[name]) then return end
        local file = io.open(root .. '\\' .. name .. '.txt', mode)
        if not file then return end
        handles[file] = true
        local limit = 256 * 1024
        local function close()
            if not handles[file] then return end
            handles[file] = nil
            return file:close()
        end
        return {
            read = function(_, format)
                if not handles[file] or not is_read then return end
                if format == '*a' then
                    local value = file:read(limit + 1)
                    if value and #value <= limit then return value end
                elseif format == '*l' or format == nil then
                    return file:read('*l')
                elseif finite(format) and format >= 0 and format <= limit and format % 1 == 0 then
                    return file:read(format)
                end
            end,
            seek = function(_, whence, offset)
                if handles[file] and is_read and whence == 'set' and offset == 0 then return file:seek(whence, offset) end
            end,
            write = function(_, value)
                if handles[file] and not is_read and type(value) == 'string' and #value <= limit then
                    return file:write(value) and true or nil
                end
            end,
            close = close,
        }
    end}, function()
        for file in pairs(handles) do
            handles[file] = nil
            pcall(file.close, file)
        end
    end
end

-- Local player fields shared with HUDdle's network readers. Verify the live
-- schema before reading any field, including after a game update.
local function pixel_player_reader()
    local avatar_type = 'vvhx8ga'
    local fields = {
        health = {'cb0453ea', 'health'}, max_health = {'9ddf0683', 'max_health'},
        grenades = {'d92082f9', 'du7kbt'}, stims = {'5f8eb478', 'ei6_t2'},
    }
    local serial, session, peer, declared, avatar, snapshot
    local next_schema, next_scan, next_read = 0, 0, 0
    local function matches(id)
        return finite(id) and id ~= 32767 and try('GameSession.game_object_exists', session, id) == true
            and try('GameSession.game_object_is_type', session, id, avatar_type) == true
    end
    return function()
        if not state.in_mission then return end
        if serial == state.serial and state.time < next_read then return snapshot end
        local s, p = try('Network.game_session'), try('Network.peer_id')
        if serial ~= state.serial or s ~= session or p ~= peer then
            serial, session, peer = state.serial, s, p
            declared, avatar, snapshot = nil, nil, nil
            next_schema, next_scan = 0, 0
        end
        next_read = state.time + 0.10
        snapshot = nil
        if not session or not peer or try('GameSession.in_session', session) ~= true then return end
        if not declared and state.time >= next_schema then
            local info = try('Network.object_info', avatar_type)
            next_schema = state.time + 2
            if type(info) == 'table' and type(info.fields) == 'table' then
                declared = {}
                for _, field in ipairs(info.fields) do
                    local id = type(field) == 'table' and field.id
                    if type(id) == 'number' and id >= 0 and id <= 4294967295 and id % 1 == 0 then
                        id = string.format('%x', id)
                    end
                    if type(id) == 'string' then declared[id:lower():gsub('^0+', '')] = true end
                end
            end
        end
        if not declared then return end
        if not matches(avatar) then avatar = nil end
        if not avatar and state.time >= next_scan then
            next_scan = state.time + 0.5
            local objects = try('GameSession.objects_owned_by', session, peer)
            if type(objects) == 'table' then
                local count = 0
                for _, id in pairs(objects) do
                    if matches(id) then avatar = id; break end
                    count = count + 1
                    if count == 512 then break end
                end
            end
        end
        if not avatar then return end
        local values = {}
        for key, field in pairs(fields) do
            if declared[field[1]] then
                local value = try('GameSession.game_object_field', session, avatar, field[2])
                if finite(value) and value >= 0 then values[key] = value end
            end
        end
        snapshot = {entity = avatar, grenades = values.grenades, stims = values.stims}
        if values.health and values.max_health and values.max_health > 0 and values.health <= values.max_health then
            snapshot.health_frac = values.health / values.max_health
            snapshot.alive = values.health > 0
        end
        return snapshot
    end
end

local function make_environment(entry, bridge, chef, tables)
    local module_cache, reported_missing = {}, {}
    local env = {
        assert = assert, error = error, ipairs = ipairs, next = next, pairs = pairs, pcall = pcall,
        rawequal = rawequal, rawget = rawget, rawset = rawset, select = select, setmetatable = setmetatable,
        getmetatable = function(value) if type(value) == 'table' then return getmetatable(value) end end,
        tonumber = tonumber, tostring = tostring, type = type, unpack = unpack, xpcall = xpcall,
        math = {}, string = {}, table = {}, os = {clock = os.clock, time = os.time, date = os.date},
        print = function(message, ...)
            local missing = type(message) == 'string' and message:match('HUD module unavailable: ([%w_/]+)')
            if missing then
                if reported_missing[missing] then return end
                reported_missing[missing] = true
            end
            info(prefix .. entry.id, message, ...)
        end,
        chef = chef, MDL3 = {gui = bridge}, stingray = tables, _VERSION = _VERSION,
        HD2NativeHudMission = function() return {in_mission = state.in_mission, now = state.time, epoch = state.serial} end,
    }
    for _, name in ipairs({'math', 'string', 'table'}) do
        for key, value in pairs(_G[name]) do env[name][key] = value end
    end
    env._G = env
    local close_files
    if entry.id == 'mods/rosensterner/minimal_hud' then
        env.io, close_files = huddle_files(chef)
    elseif entry.id == 'mods/hd2demo/ds2_hud' then
        env.HD2NativeHudPlayer = pixel_player_reader()
    end
    env.loadstring = function(source, name)
        if type(source) ~= 'string' or source:byte(1) == 27 then return nil, 'expected Lua source' end
        local fn, err = loadstring(source, name)
        if not fn then return nil, err end
        return setfenv(fn, env)
    end
    env.setfenv = function(fn, globals)
        if type(fn) == 'function' and getfenv(fn) == env then return setfenv(fn, globals) end
        return fn
    end
    env.require = function(name)
        if module_cache[name] ~= nil then return module_cache[name] end
        local source = entry.modules and entry.modules[name]
        if not source then error('HUD module unavailable: ' .. tostring(name), 2) end
        local result = assert(env.loadstring(source, '@' .. name))()
        module_cache[name] = result == nil and true or result
        return module_cache[name]
    end
    return env, close_files
end

local function start(entries)
    local previous_update, previous_shutdown = update, shutdown
    local running, started = {}, false
    local function stop(item)
        if item.stopped then return end
        item.stopped = true
        if type(item.shutdown) == 'function' then
            local ok, err = pcall(item.shutdown)
            if not ok then info(prefix .. item.id .. ' shutdown: ' .. tostring(err)) end
        end
        if item.close_files then item.close_files() end
        for cv in pairs(item.canvases) do cv:destroy() end
    end
    local function load_entry(entry)
        local bridge, canvases = new_canvases()
        local tables = read_api()
        local chef, tick_watches = new_chef(tables)
        local env, close_files = make_environment(entry, bridge, chef, tables)
        local item = {id = entry.id, canvases = canvases, tick_watches = tick_watches, close_files = close_files}
        local ok, module = pcall(function()
            local fn = assert(env.loadstring(entry.source, '@' .. entry.id))
            return fn(entry.id == 'mods/rosensterner/minimal_hud' and chef or nil)
        end)
        if not ok then stop(item); error(module, 0) end
        if type(module) == 'table' then
            item.update, item.render, item.shutdown = module.update, module.render, module.shutdown
            if type(module.init) == 'function' then module.init() end
        else
            item.update, item.render, item.shutdown = env.update, env.render, env.shutdown
            if type(env.init) == 'function' then env.init() end
        end
        if type(item.update) ~= 'function' and type(item.render) ~= 'function' then error('missing HUD frame callback') end
        running[#running + 1] = item
        info(prefix .. entry.id .. ' started')
    end
    local function frame(dt)
        dt = finite(dt) and math.max(0, math.min(dt, 0.25)) or 0
        tick_world(dt)
        if not started and state.world and state.elapsed >= 0.35 then
            started = true
            for _, entry in ipairs(entries) do
                local ok, err = pcall(load_entry, entry)
                if not ok then info(prefix .. entry.id .. ' failed to start: ' .. tostring(err)) end
            end
        end
        for _, item in ipairs(running) do
            if not item.stopped then
                local ok, err = pcall(function()
                    item.tick_watches()
                    if item.update then item.update(dt) end
                    if item.render and state.in_mission then item.render() end
                    for _, draw in pairs(item.canvases) do draw() end
                end)
                if not ok then
                    info(prefix .. item.id .. ' stopped: ' .. tostring(err))
                    stop(item)
                end
            end
        end
        trim_text()
    end
    update = function(dt, ...)
        local function after(...)
            frame(dt)
            return ...
        end
        if type(previous_update) == 'function' then return after(previous_update(dt, ...)) end
        return after()
    end
    shutdown = function(...)
        for _, item in ipairs(running) do stop(item) end
        release_gui()
        if type(previous_shutdown) == 'function' then return previous_shutdown(...) end
    end
end

return start
