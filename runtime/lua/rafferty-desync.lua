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
