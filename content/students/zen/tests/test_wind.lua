function test_wind_all()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local a = W:ally{ template = "test_dps", x = 6, y = 6 }
  W:cast(me)
  expect.has(a, "buff")
  W:fire(me, "on_timer")
  expect.has(me, "buff")
end
