-- Rafferty: own desync functions. Loaded after engine-lib.lua and engine-desync.lua.

-- Decoys marked with a stale timestamp (tcp_ts) are only harmless when the connection uses TCP
-- timestamps. Windows leaves them off by default, and then the decoy would reach the server as
-- real data and break the connection. Without timestamps such a decoy gets an old packet number
-- instead, which every server throws away.
local engine_apply_fooling = apply_fooling
function apply_fooling(desync, dis, fooling_options)
	local options = fooling_options or desync.arg
	local packet = dis or desync.dis
	if options and options.tcp_ts and packet.tcp and not find_tcp_option(packet.tcp.options, TCP_KIND_TS) then
		local safe = {}
		for k, v in pairs(options) do safe[k] = v end
		safe.tcp_ts = nil
		if not safe.tcp_seq then safe.tcp_seq = "-10000" end
		if not safe.tcp_ack then safe.tcp_ack = "-66000" end
		DLOG("rafferty: no tcp timestamps here, decoy marked by packet number")
		options = safe
	end
	return engine_apply_fooling(desync, dis, options)
end

-- Sends the handshake in pieces next to a twin: the same handshake, byte for byte, with the site
-- name replaced by an allowed one of the same length. Whichever copy the DPI keeps, the first or
-- the last, it puts together a valid handshake for the allowed site. Works on the whole handshake,
-- so it does not matter that modern browsers send it in two packets.
-- standard args : direction, payload, fooling, ip_id, rawsend, reconstruct. FOOLING AND REPEATS APPLY ONLY TO THE TWIN.
-- arg : host=<str> - allowed name, "random.template" is generated when the real name is longer
-- arg : pos=<posmarker list> - where to cut. default "host,midsld,endhost"
-- arg : reverse - send the pieces last to first
-- arg : lead - send the whole twin before anything real
-- arg : after - repeat the twin piece after the real one
function twin(ctx, desync)
	if not desync.dis.tcp then
		if not desync.dis.icmp then instance_cutoff_shim(ctx, desync) end
		return
	end
	direction_cutoff_opposite(ctx, desync)
	local data = desync.reasm_data or desync.dis.payload
	if #data==0 or not direction_check(desync) or not payload_check(desync) then return end
	if replay_first(desync) then
		local name = resolve_range(data, desync.l7payload, "host,endhost-1", true)
		if not name then
			DLOG("twin: no site name in this packet")
			return
		end
		local fake = string.sub(data,1,name[1]-1)..genhost(name[2]-name[1]+1, desync.arg.host or "www.google.com")..string.sub(data,name[2]+1)
		local opts_real = {rawsend = rawsend_opts_base(desync), reconstruct = {}, ipfrag = {}, ipid = desync.arg, fooling = {tcp_ts_up = desync.arg.tcp_ts_up}}
		local opts_fake = {rawsend = rawsend_opts(desync), reconstruct = reconstruct_opts(desync), ipfrag = {}, ipid = desync.arg, fooling = desync.arg}

		local pos = resolve_multi_pos(data, desync.l7payload, desync.arg.pos or "host,midsld,endhost")
		delete_pos_1(pos)

		if desync.arg.lead and not rawsend_payload_segmented(desync, fake, 0, opts_fake) then return VERDICT_PASS end

		local first, last, step = 0, #pos, 1
		if desync.arg.reverse then first, last, step = #pos, 0, -1 end
		for i=first,last,step do
			local from = pos[i] or 1
			local to = i<#pos and pos[i+1]-1 or #data
			-- only the pieces that carry the name differ from the twin
			local named = from<=name[2] and to>=name[1]
			local decoy = string.sub(fake,from,to)
			if named and not rawsend_payload_segmented(desync, decoy, from-1, opts_fake) then return VERDICT_PASS end
			if not rawsend_payload_segmented(desync, string.sub(data,from,to), from-1, opts_real) then return VERDICT_PASS end
			if named and desync.arg.after and not rawsend_payload_segmented(desync, decoy, from-1, opts_fake) then return VERDICT_PASS end
		end
		replay_drop_set(desync)
		return VERDICT_DROP
	end
	if replay_drop(desync) then return VERDICT_DROP end
end

-- A line for the program that runs the engine. It starts with "@rafferty" and goes out at once.
function rafferty_tell(text)
	io.stderr:write("@rafferty "..text.."\n")
	io.stderr:flush()
end

-- A silently dropped QUIC packet makes the browser wait: about a third of a second on every new video
-- server. "refuse" drops the packet too, but also answers "port unreachable" in the server's name,
-- and the browser takes TCP at once.
function refuse(ctx, desync)
	local dis = desync.dis
	if not dis.udp then
		if not dis.icmp then instance_cutoff_shim(ctx, desync) end
		return
	end
	direction_cutoff_opposite(ctx, desync)
	if not desync.outgoing or not payload_check(desync, "all") then return end
	if not dis.frag_off then
		local raw = reconstruct_dissect(dis)
		local back = deepcopy(dis)
		dis_reverse(back)
		back.udp = nil
		if dis.ip and raw then
			-- the header of the refused packet and the first 8 bytes after it
			back.payload = string.sub(raw, 1, #reconstruct_iphdr(dis.ip) + 8)
			back.icmp = {icmp_type = ICMP_DEST_UNREACH, icmp_code = ICMP_UNREACH_PORT, icmp_cksum = 0, icmp_data = 0}
			back.ip.ip_ttl = 64
			fix_ip_proto(back)
			rawsend_dissect(back, {ifout = desync.ifin, fwmark = 0})
		elseif dis.ip6 and raw then
			back.payload = string.sub(raw, 1, 1232)
			back.icmp = {icmp_type = ICMP6_DST_UNREACH, icmp_code = ICMP6_DST_UNREACH_NOPORT, icmp_cksum = 0, icmp_data = 0}
			back.ip6.exthdr, back.ip6.ip6_hlim = {}, 64
			fix_ip_proto(back)
			rawsend_dissect(back, {ifout = desync.ifin, fwmark = 0})
		end
	end
	return VERDICT_DROP
end

-- Video servers differ: one answers, the next one is frozen by the provider after the first piece
-- of video or never answers at all. A browser waits for such a connection for up to twenty seconds.
-- "revive" watches what the browser sends. When the same packet goes out again and again without an
-- answer, it resets the connection on both sides, and the browser opens a new one at once.
-- A server that did not even answer the handshake gets the next technique ("turn") on the new
-- connection; one that failed with every turn is refused for a minute, so the player takes the spare server.
-- Every video may live on a server of its own, so a new server starts with the turn that has done best so far.
-- The site itself is watched the same way: its connection stays open for as long as the page does, and
-- once it is frozen the next click waits for nothing. The site has no spare servers, so it is never refused.
-- arg : turns=<int> - how many techniques follow, each wrapped in "turn"
-- arg : group=<str> - what these connections are for; every group learns its own best turn
-- arg : norest - never refuse a server
local servers, server_count, scores = {}, 0, {}
-- a handshake is judged sooner: nothing is lost with it
local HELLO_REPEATS, HELLO_SECONDS = 2, 1
local STUCK_REPEATS, STUCK_SECONDS = 3, 2
local RESET_LIMIT, RESET_PERIOD, REST_SECONDS, SERVER_LIMIT = 16, 60, 60, 512

local function best_turn(score, turns)
	local best = 1
	for i=2,turns do if (score[i] or 0) > (score[best] or 0) then best = i end end
	return best
end

local function rate(score, turn, change)
	score[turn] = math.max(-5, math.min(5, (score[turn] or 0) + change))
end

local function server_of(name, now, turns, score)
	local server = servers[name]
	if not server then
		if server_count >= SERVER_LIMIT then servers, server_count = {}, 0 end
		server = {turn=best_turn(score, turns), failed=0, stalls=0, stalled_at=0, resets=0, since=now}
		servers[name], server_count = server, server_count + 1
	end
	if now - server.since >= RESET_PERIOD or now < server.since then server.resets, server.since = 0, now end
	return server
end

local function reset_both(ctx, desync)
	local reset = deepcopy(desync.dis)
	dis_reverse(reset)
	reset.payload, reset.tcp.options = "", {}
	reset.tcp.th_flags, reset.tcp.th_win = TH_RST, 0
	if not rawsend_dissect(reset, {ifout = desync.ifin, fwmark = 0}) then return false end
	reset = deepcopy(desync.dis)
	reset.payload, reset.tcp.options = "", {}
	reset.tcp.th_flags, reset.tcp.th_win = TH_RST + TH_ACK, 0
	rawsend_dissect(reset, rawsend_opts_base(desync))
	-- nothing after this call may touch the packet
	if ctx then execution_plan_cancel(ctx) end
	return true
end

function revive(ctx, desync)
	local dis, track = desync.dis, desync.track
	if not dis.tcp then
		if not dis.icmp then instance_cutoff_shim(ctx, desync) end
		return
	end
	direction_cutoff_opposite(ctx, desync)
	if not desync.outgoing or not track or not track.lua_state or not track.hostname or #dis.payload==0 then return end

	local now, turns = os.time(), tonumber(desync.arg.turns) or 1
	local group = desync.arg.group or "video"
	local score = scores[group]
	if not score then score = {} scores[group] = score end
	local server = server_of(track.hostname, now, turns, score)
	local tcp, state = dis.tcp, track.lua_state.revive
	if not state then
		state = {turn = server.turn, ack = tcp.th_ack, top = tcp.th_seq, seq = nil, repeats = 0, moved = now}
		track.lua_state.revive = state
		if server.rest_until and now < server.rest_until and server.rest_until - now <= REST_SECONDS and desync.l7payload=="tls_client_hello" then
			if reset_both(ctx, desync) then return VERDICT_DROP end
		end
	end

	if not state.answered and seq_gt(tcp.th_ack, state.ack) then
		state.answered = true
		server.failed, server.rest_until = 0, nil
		if not server.rated then
			server.rated = true
			rate(score, state.turn, 1)
		end
	end

	local finish = u32add(tcp.th_seq, #dis.payload)
	if seq_gt(finish, state.top) then
		-- something new: the connection is moving
		state.top, state.seq, state.repeats, state.moved = finish, nil, 0, now
		return
	end
	if state.seq ~= tcp.th_seq then
		state.seq, state.repeats = tcp.th_seq, 0
	end
	state.repeats = state.repeats + 1
	if state.repeats < (state.answered and STUCK_REPEATS or HELLO_REPEATS)
		or now - state.moved < (state.answered and STUCK_SECONDS or HELLO_SECONDS)
		or server.resets >= RESET_LIMIT then return end

	-- several connections opened together fail together: move on only once
	if state.turn == server.turn and not state.counted then
		state.counted = true
		if state.answered then
			server.stalls = now - server.stalled_at <= 120 and server.stalls + 1 or 1
			server.stalled_at = now
			if server.stalls >= 2 then server.turn, server.stalls = server.turn % turns + 1, 0 end
		else
			rate(score, server.turn, -1)
			server.turn, server.failed, server.rated = server.turn % turns + 1, server.failed + 1, false
			if server.failed >= turns then
				server.failed = 0
				if not desync.arg.norest then server.rest_until = now + REST_SECONDS end
			end
		end
	end
	server.resets = server.resets + 1
	if server.resets <= 4 then rafferty_tell("revive "..(state.answered and "stalled" or "silent").." "..track.hostname.." "..server.turn) end
	if reset_both(ctx, desync) then return VERDICT_DROP end
end

-- Runs another function only on connections whose turn it is. See "revive".
-- arg : n=<int> - the turn
-- arg : run=<function> - its own arguments follow as usual
function turn(ctx, desync)
	local state = desync.track and desync.track.lua_state and desync.track.lua_state.revive
	if (state and state.turn or 1) == tonumber(desync.arg.n) then return _G[desync.arg.run](ctx, desync) end
end
