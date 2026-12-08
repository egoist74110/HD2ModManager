local avatar, world = {}, {}
local scans, created, updated, destroyed = 0, 0, 0, 0
local tick = 0

local function point(x, y, z)
    return {x = x, y = y, z = z}
end

stingray = {
    Application = {
        main_world = function() return world end,
        worlds = function() return {world} end,
        resolution = function() return 1920, 1080 end,
        can_get = function(kind) return kind == 'runtime_font' or kind == 'material' end,
    },
    World = {
        num_levels = function() return 20 end,
        units_by_resource = function(w, id)
            assert(w == world and id == '4d1c334d294dfa97')
            scans = scans + 1
            return {avatar}
        end,
        create_screen_gui = function(w, mode) return {mode = mode, world = w} end,
        destroy_gui = function(w, g) assert(w == g.world) end,
    },
    IdString64 = {from_hex = function(id) return id end},
    Unit = {
        alive = function(unit) return unit == avatar end,
        has_node = function(unit, name) return unit == avatar and name == 'weapon' end,
        node = function() return 7 end,
        num_scene_graph_items = function() return 8 end,
        world_position = function(unit, node)
            assert(unit == avatar and (node == 1 or node == 7))
            return point(node, 2, 3)
        end,
        world_rotation = function(unit, node)
            assert(unit == avatar and node == 7)
            return point(1, 0, 0)
        end,
    },
    Vector3 = setmetatable({to_elements = function(v) return v.x, v.y, v.z end},
        {__call = function(_, ...) return point(...) end}),
    Quaternion = {forward = function(q) return q end},
    Color = point,
    Gui = {
        text = function(g, value)
            assert(g.mode == 'scale' and value == 'AMMO')
            created = created + 1
            return created
        end,
        text_extents = function(g, value)
            assert(g.mode == 'scale')
            return point(0, 0), point(20, 10), point(#value * 6, 0)
        end,
        update_text = function(g, id, value)
            assert(g.mode == 'scale' and id == 1 and value == 'EMPTY')
            updated = updated + 1
        end,
        destroy_text = function(g, id)
            assert(g.mode == 'scale' and id == 1)
            destroyed = destroyed + 1
        end,
    },
}

update = function() return 'previous' end
local start = assert(loadfile('HD2RuntimeArmorOverride/src/native_hud.lua'))()
start({{id = 'mods/rosensterner/minimal_hud', source = [=[
local chef = ...
local watch = chef.watch({['4d1c334d294dfa97'] = true, ['46cab355bd8d4d37'] = true}, 2)
local ready = 0
return {update = function()
    if #watch.items == 0 then return end
    local unit = watch.items[1].unit
    assert(chef.unit_kind(unit) == '4d1c334d294dfa97')
    assert(chef.unit_node(unit, 'weapon') == 7)
    assert(chef.unit_position(unit, 'weapon') == 7)
    assert(chef.unit_position(unit, 'missing') == nil)
    assert(chef.unit_position(unit, 99) == nil)
    local x, y, z = chef.unit_rotation(unit, 7)
    assert(x == 1 and y == 0 and z == 0)
    assert(#chef.units_near(1, 2, 3, 0.1, watch) == 1)
    ready = ready + 1
    if ready < 3 then
        assert(chef.text(20, 10, ready == 1 and 'AMMO' or 'EMPTY', 1, {255, 255, 255}, 900) > 0)
    end
end}
]=]}})

for _ = 1, 8 do
    tick = tick + 1
    assert(update(0.1) == 'previous')
end
assert(tick == 8 and scans == 1)
assert(created == 1 and updated == 1 and destroyed == 1)
shutdown()
print('PASS native HUD: watched avatar, weapon node, retained ammo text and cleanup')

local original_getenv, original_io = os.getenv, io
local original_print = print
local saw_health_change = false
print = function(first, second, ...)
    if second == 'LOCAL_HEALTH_CHANGED' then saw_health_change = true end
    original_print(first, second, ...)
end
local opened, closed = 0, 0
local sync_root = 'C:\\FakeAppData\\Arrowhead\\Helldivers2'
os.getenv = function(key) if key == 'APPDATA' then return 'C:\\FakeAppData' end end
io = {
    open = function(path, mode)
        opened = opened + 1
        if mode == 'r' then
            assert(path == sync_root .. '\\minimal_hud_dial_status.txt')
            return {
                read = function(_, count)
                    assert(count > 128)
                    return 'running|1000|1.6.0|left ctrl'
                end,
                close = function() closed = closed + 1 end,
            }
        end
        assert(mode == 'wb' and path == sync_root .. '\\minimal_hud_settings_state.txt')
        return {
            write = function(_, value) assert(value == 'state'); return true end,
            close = function() closed = closed + 1 end,
        }
    end,
}
local health = 75
stingray.Network = {
    game_session = function() return 'session' end,
    peer_id = function() return 'me' end,
    object_info = function(name)
        assert(name == 'vvhx8ga')
        return {fields = {{id = 'cb0453ea'}, {id = '9ddf0683'}, {id = '5f8eb478'}}}
    end,
}
stingray.GameSession = {
    in_session = function() return true end,
    objects_owned_by = function(_, peer) assert(peer == 'me'); return {10, 25} end,
    game_object_exists = function() return true end,
    game_object_is_type = function(_, id, name) return id == 25 and name == 'vvhx8ga' end,
    game_object_field = function(_, id, name)
        assert(id == 25)
        if name == 'health' then return health end
        if name == 'max_health' then return 100 end
        if name == 'ei6_t2' then return 2 end
        error('field was not declared: ' .. name)
    end,
}
start = assert(loadfile('HD2RuntimeArmorOverride/src/native_hud.lua'))()
start({
    {id = 'mods/rosensterner/minimal_hud', source = [=[
local chef = ...
local root = assert(chef.log_directory)
assert(io.open(root .. '\\..\\minimal_hud_dial_status.txt','r') == nil)
assert(io.open(root .. '\\minimal_hud_dial_status.txt','w') == nil)
assert(io.open(root .. '\\unrelated.txt','r') == nil)
local status = assert(io.open(root .. '\\minimal_hud_dial_status.txt','r'))
assert(status:read('*a'):match('^running'))
status:close()
local state = assert(io.open(root .. '\\minimal_hud_settings_state.txt','wb'))
assert(state:write('state'))
return {update = function() end}
]=]},
    {id = 'mods/hd2demo/ds2_hud', source = [=[
local first
return {update = function()
    assert(io == nil)
    local value = assert(HD2NativeHudPlayer())
    assert(value.entity == 25 and value.alive and value.stims == 2 and value.grenades == nil)
    assert(value.health_frac == 0.75 or value.health_frac == 0.5)
    if first and value.health_frac ~= first then print('LOCAL_HEALTH_CHANGED') end
    first = value.health_frac
end}
]=]},
})
for _ = 1, 6 do update(0.1) end
health = 50
for _ = 1, 3 do update(0.1) end
shutdown()
os.getenv, io, print = original_getenv, original_io, original_print
assert(saw_health_change and opened == 2 and closed == 2)
print('PASS native HUD: Companion protocol isolation and handle cleanup')
