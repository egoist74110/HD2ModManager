from audit import LuaRuntime, source
s=lines=source()
L=LuaRuntime(register_eval=False,register_builtins=False,max_memory=140000000)
run=L.eval("""function(src)
local env={};for k in string.gmatch('assert error getmetatable ipairs next pairs pcall select setmetatable tonumber tostring type unpack xpcall rawequal rawget rawset math string table bit coroutine','%S+') do env[k]=_G[k] end
env._G=env
env.os={clock=function()return 1 end,time=function()return 1 end,getenv=function(k)if k=='HUDDLE_TEST' then return '1' end end}
local chef={time=env.os.clock,log=function() end, notify=function()end,in_mission=function()return false end}
local opts={}
chef.option=function(id,spec) opts[#opts+1]={id,spec}; return spec.default end
chef.on_change=function()end
chef.bind=function()end
env.chef=chef
local f=setfenv(assert(loadstring(src,'core')),env)
local M=f(chef)
return M,opts,chef
end""")
