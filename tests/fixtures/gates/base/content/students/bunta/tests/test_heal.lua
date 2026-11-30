function test_heal_casts()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  W:ally{ template = "test_tank", x = 6, y = 5 }
  W:cast(me)
  W:run(0.5)
  expect.ge(#W:events("skill_cast"), 1, "スキルが発動していない")
  expect.no_error(W)
end
