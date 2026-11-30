function test_cast_without_down_allies()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  W:ally{ template = "test_tank", x = 6, y = 5 }
  W:cast(me)
  expect.no_error(W)
end

function test_alarm_clock()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  W:fire(me, "on_down")
  W:run(2)
  expect.ge(#W:events("lua_log"), 1)
end
