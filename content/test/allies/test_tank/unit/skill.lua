function cast(me)
  me:taunt(me:area("self_circle", { radius = P.radius }), { sec = P.sec })
end
