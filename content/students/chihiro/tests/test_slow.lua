function test_slow_hits_group()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local a = W:enemy{ type = "dummy", x = 7, y = 5 }
  local b = W:enemy{ type = "dummy", x = 7, y = 6 }
  W:cast(me)
  W:run(0.2)
  expect.has(a, "slow")
  expect.has(b, "slow")
  expect.no_error(W)
end

function test_no_enemy_no_error()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  W:cast(me)
  expect.no_error(W)
end

function test_staff_slows_target()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:fire(me, "on_attack", e)
  expect.has(e, "slow")
end
