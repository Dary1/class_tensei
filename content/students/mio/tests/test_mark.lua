function test_mark_boss_first()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local boss = W:enemy{ type = "dummy_boss", x = 8, y = 5 }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  expect.has(boss, "mark")
  W:fire(me, "on_kill", e)
  expect.no_error(W)
end
