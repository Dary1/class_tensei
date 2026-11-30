function test_hits_boss_only()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  local boss = W:enemy{ type = "dummy_boss", x = 7, y = 5 }
  local small = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  expect.lt(boss.hp, boss.max_hp, "ボスにダメージが入っていない")
  expect.eq(small.hp, small.max_hp, "ザコにはダメージが入らないはず")
  W:fire(me, "on_skill")
  expect.has(boss, "mark")
end

function test_no_boss()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  expect.no_error(W)
end
