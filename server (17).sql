create schema if not exists extensions;
create extension if not exists pgcrypto with schema extensions;
create schema if not exists ge_private;
revoke all on schema ge_private from public, anon, authenticated;

create sequence if not exists ge_private.user_code start 1001;

create table if not exists ge_private.users (
    id serial primary key,
    code int not null unique default nextval('ge_private.user_code'),
    email text not null unique,
    pass text not null,
    device text unique,
    token text unique,
    name text not null,
    role text not null default 'user' check (role in ('user', 'support', 'admin', 'creator')),
    coins int not null default 700,
    gems int not null default 10,
    games int not null default 0,
    wins int not null default 0,
    minutes int not null default 0,
    points int not null default 0,
    avatar_ver int not null default 0,
    ban_count int not null default 0,
    last_ip text not null default '',
    seen_at timestamptz not null default now(),
    created_at timestamptz not null default now()
);

alter table ge_private.users add column if not exists glow_until timestamptz;
alter table ge_private.users alter column coins set default 700;
alter table ge_private.users alter column gems set default 10;
alter table ge_private.users add column if not exists avatar_free_used boolean not null default false;
alter table ge_private.users add column if not exists daily_day int not null default 0;
alter table ge_private.users add column if not exists daily_at timestamptz;

create table if not exists ge_private.rankings (
    kind text primary key check (kind in ('monthly', 'seasonal')),
    days int not null default 30,
    prizes jsonb not null default '[]',
    running boolean not null default false,
    settled boolean not null default true,
    round int not null default 0,
    started_at timestamptz,
    ends_at timestamptz
);
insert into ge_private.rankings(kind, days, prizes) values
 ('monthly', 30, '[{"from":1,"to":1,"gems":0,"coins":0,"glow":0},{"from":2,"to":2,"gems":0,"coins":0,"glow":0},{"from":3,"to":3,"gems":0,"coins":0,"glow":0},{"from":4,"to":10,"gems":0,"coins":0,"glow":0},{"from":11,"to":50,"gems":0,"coins":0,"glow":0}]'),
 ('seasonal', 90, '[{"from":1,"to":1,"gems":0,"coins":0,"glow":0},{"from":2,"to":2,"gems":0,"coins":0,"glow":0},{"from":3,"to":3,"gems":0,"coins":0,"glow":0},{"from":4,"to":10,"gems":0,"coins":0,"glow":0},{"from":11,"to":50,"gems":0,"coins":0,"glow":0}]')
on conflict do nothing;

create table if not exists ge_private.rank_base (
    kind text not null,
    round int not null,
    user_id int not null,
    base int not null,
    primary key (kind, round, user_id)
);

create table if not exists ge_private.purchases (
    token text primary key,
    user_id int not null,
    sku text not null,
    gems int not null,
    created_at timestamptz not null default now()
);

alter table ge_private.settings add column if not exists server_secret text not null default '';

create table if not exists ge_private.avatars (
    user_id int primary key references ge_private.users(id) on delete cascade,
    data text not null
);

create table if not exists ge_private.avatar_requests (
    user_id int primary key references ge_private.users(id) on delete cascade,
    data text not null,
    created_at timestamptz not null default now()
);

create table if not exists ge_private.bans (
    id serial primary key,
    user_id int not null references ge_private.users(id) on delete cascade,
    by_id int references ge_private.users(id) on delete set null,
    reason text not null,
    days int not null,
    created_at timestamptz not null default now(),
    until_at timestamptz not null,
    lifted_at timestamptz
);

create table if not exists ge_private.ip_bans (
    ip text not null,
    ban_id int not null references ge_private.bans(id) on delete cascade,
    primary key (ip, ban_id)
);

create table if not exists ge_private.notices (
    id serial primary key,
    title text not null,
    body text not null,
    created_at timestamptz not null default now()
);

create table if not exists ge_private.name_slots (
    user_id int not null references ge_private.users(id) on delete cascade,
    slot int not null check (slot between 0 and 3),
    name text not null,
    status text not null,
    primary key (user_id, slot)
);

create table if not exists ge_private.reports (
    id serial primary key,
    who_id int not null references ge_private.users(id) on delete cascade,
    target_id int not null references ge_private.users(id) on delete cascade,
    reason text not null,
    created_at timestamptz not null default now()
);

create table if not exists ge_private.lobbies (
    id serial primary key,
    name text not null,
    code text not null,
    pass text not null default '',
    owner_id int not null unique references ge_private.users(id) on delete cascade,
    created_at timestamptz not null default now()
);

create table if not exists ge_private.players (
    user_id int primary key references ge_private.users(id) on delete cascade,
    lobby_id int not null references ge_private.lobbies(id) on delete cascade,
    seat serial,
    ready boolean not null default false,
    mic boolean not null default false,
    vote int not null default 0,
    vote_at timestamptz not null default now()
);

create table if not exists ge_private.blocks (
    owner_id int not null references ge_private.users(id) on delete cascade,
    blocked_id int not null references ge_private.users(id) on delete cascade,
    primary key (owner_id, blocked_id)
);

create table if not exists ge_private.tries (
    ip text not null,
    at timestamptz not null default now()
);

create table if not exists ge_private.settings (
    one boolean primary key default true check (one),
    auto_approve_names boolean not null default true
);
insert into ge_private.settings(one) values (true) on conflict do nothing;
update ge_private.settings set server_secret = 'ge-1a58f2a2879e47e2f2d1506a023a4f6ade9ecc0801a09f8d';

create or replace function ge_private.fail(p_code text, p_extra jsonb default '{}') returns void
language plpgsql as $$
begin
    raise exception using message = p_code, detail = p_extra::text, errcode = 'P0001';
end $$;

create or replace function ge_private.txt(p jsonb, k text) returns text
language sql immutable as $$ select btrim(coalesce(p->>k, '')) $$;

create or replace function ge_private.num(p jsonb, k text, lo int, hi int) returns int
language plpgsql as $$
declare v text := btrim(coalesce(p->>k, ''));
begin
    if v !~ '^-?[0-9]{1,9}$' then perform ge_private.fail('invalid'); end if;
    if v::int < lo or v::int > hi then perform ge_private.fail('invalid'); end if;
    return v::int;
end $$;

create or replace function ge_private.client_ip() returns text
language plpgsql stable as $$
declare h jsonb;
begin
    h := nullif(current_setting('request.headers', true), '')::jsonb;
    return btrim(split_part(coalesce(h->>'cf-connecting-ip', h->>'x-real-ip', h->>'x-forwarded-for', ''), ',', 1));
exception when others then return '';
end $$;

create or replace function ge_private.ban_info(p_user int) returns jsonb
language sql stable as $$
    select jsonb_build_object('reason', reason, 'days', ceil(extract(epoch from until_at - now()) / 86400)::int, 'secs', greatest(0, floor(extract(epoch from until_at - now()))::int))
    from ge_private.bans where user_id = p_user and lifted_at is null and until_at > now()
    order by until_at desc limit 1
$$;

create or replace function ge_private.card(p_user int) returns jsonb
language sql stable as $$
    select jsonb_build_object('uid', id, 'code', code, 'name', name, 'role', role, 'games', games, 'wins', wins,
                              'minutes', minutes, 'points', points, 'avatarVer', avatar_ver,
                              'glow', coalesce(glow_until > now(), false))
    from ge_private.users where id = p_user
$$;

create or replace function ge_private.lobby_json(p_lobby int) returns jsonb
language sql stable as $$
    select jsonb_build_object(
        'id', l.id::text, 'name', l.name, 'code', l.code, 'locked', l.pass <> '', 'owner', l.owner_id, 'ownerName', o.name,
        'players', coalesce((
            select jsonb_agg(jsonb_build_object('uid', u.id, 'code', u.code, 'name', u.name, 'role', u.role, 'avatarVer', u.avatar_ver,
                                                'ready', p.ready, 'mic', p.mic,
                                                'vote', case when p.vote_at > now() then p.vote else 0 end)
                             order by (u.id = l.owner_id) desc, p.seat)
            from ge_private.players p join ge_private.users u on u.id = p.user_id where p.lobby_id = l.id), '[]'::jsonb))
    from ge_private.lobbies l join ge_private.users o on o.id = l.owner_id where l.id = p_lobby
$$;

create or replace function ge_private.cleanup() returns void
language sql as $$
    delete from ge_private.lobbies l using ge_private.users u
     where u.id = l.owner_id and u.seen_at < now() - interval '60 seconds';
    delete from ge_private.players p using ge_private.users u
     where u.id = p.user_id and u.seen_at < now() - interval '60 seconds';
    delete from ge_private.notices where created_at < now() - interval '30 days';
$$;

create or replace function ge_private.leave_all(p_user int) returns void
language sql as $$
    delete from ge_private.lobbies where owner_id = p_user;
    delete from ge_private.players where user_id = p_user;
$$;

create or replace function ge_private.snapshot(p_user int) returns jsonb
language plpgsql as $$
declare
    u ge_private.users;
    v_room int;
    v jsonb;
begin
    perform ge_private.cleanup();
    select * into u from ge_private.users where id = p_user;
    select lobby_id into v_room from ge_private.players where user_id = p_user;
    v := jsonb_build_object(
        'ok', true, 'snap', true, 'id', u.id, 'userCode', u.code, 'name', u.name, 'role', u.role,
        'noticeIds', (select coalesce(jsonb_agg(id order by id), '[]'::jsonb) from ge_private.notices),
        'coins', u.coins, 'gems', u.gems, 'games', u.games, 'wins', u.wins, 'minutes', u.minutes, 'points', u.points,
        'avatarVer', u.avatar_ver, 'glow', coalesce(u.glow_until > now(), false),
        'avatarFree', not u.avatar_free_used,
        'dailyDay', u.daily_day,
        'dailyLeft', case when u.daily_at is null or u.daily_at <= now() - interval '24 hours' then 0
                          else ceil(extract(epoch from u.daily_at + interval '24 hours' - now()))::int end,
        'avatarPending', exists (select 1 from ge_private.avatar_requests where user_id = u.id),
        'pending', case when u.role = 'user' then 0 else
                   (select count(*) from ge_private.name_slots where status = 'pending') + (select count(*) from ge_private.avatar_requests) end,
        'inRoom', v_room is not null,
        'lobbies', coalesce((select jsonb_agg(ge_private.lobby_json(id) order by id desc) from ge_private.lobbies), '[]'::jsonb),
        'names', (select jsonb_agg(jsonb_build_object('name', coalesce(n.name, ''), 'status', coalesce(n.status, '')) order by g.i)
                    from generate_series(0, 3) as g(i)
                    left join ge_private.name_slots n on n.user_id = u.id and n.slot = g.i),
        'blocked', coalesce((select jsonb_agg(jsonb_build_object('uid', b.id, 'name', b.name) order by b.name)
                    from ge_private.blocks k join ge_private.users b on b.id = k.blocked_id where k.owner_id = u.id), '[]'::jsonb));
    if v_room is not null then v := v || jsonb_build_object('room', ge_private.lobby_json(v_room)); end if;
    return v;
end $$;

create or replace function ge_private.start_session(p_user int) returns jsonb
language plpgsql as $$
declare t text := encode(extensions.gen_random_bytes(32), 'hex');
begin
    update ge_private.users set token = encode(extensions.digest(t, 'sha256'), 'hex'), seen_at = now(),
           last_ip = ge_private.client_ip() where id = p_user;
    return ge_private.snapshot(p_user) || jsonb_build_object('token', t);
end $$;

create or replace function ge_private.auth_action(p jsonb) returns jsonb
language plpgsql as $$
declare
    a text := ge_private.txt(p, 'action');
    v_email text := lower(ge_private.txt(p, 'email'));
    v_pass text := coalesce(p->>'password', '');
    v_device text := ge_private.txt(p, 'device');
    v_name text := ge_private.txt(p, 'name');
    v_ip text := ge_private.client_ip();
    v_owner ge_private.users;
    u ge_private.users;
    v_ip_banned boolean;
    v_ban jsonb;
begin
    if v_email !~ '^[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}$' or char_length(v_email) > 100
       or char_length(v_pass) < 6 or octet_length(v_pass) > 72
       or char_length(v_device) < 8 or char_length(v_device) > 128 then
        perform ge_private.fail('invalid');
    end if;
    v_ip_banned := v_ip <> '' and exists (
        select 1 from ge_private.ip_bans i join ge_private.bans b on b.id = i.ban_id
         where i.ip = v_ip and b.lifted_at is null and b.until_at > now());
    select * into v_owner from ge_private.users where device = v_device;

    if a = 'register' then
        if v_ip_banned then perform ge_private.fail('ip_banned'); end if;
        if char_length(v_name) < 2 or char_length(v_name) > 20 then perform ge_private.fail('invalid'); end if;
        if v_owner.id is not null then
            perform ge_private.fail('device_bound', jsonb_build_object('email', v_owner.email));
        end if;
        if exists (select 1 from ge_private.users where email = v_email) then perform ge_private.fail('email_taken'); end if;
        insert into ge_private.users(email, pass, device, name)
        values (v_email, extensions.crypt(v_pass, extensions.gen_salt('bf', 8)), v_device, v_name)
        returning * into u;
        return ge_private.start_session(u.id);
    end if;

    select * into u from ge_private.users where email = v_email;
    if v_owner.id is not null and v_owner.email <> v_email then
        perform ge_private.fail('device_bound', jsonb_build_object('email', v_owner.email));
    end if;
    if u.id is null or u.pass <> extensions.crypt(v_pass, u.pass) then perform ge_private.fail('wrong_login'); end if;
    if u.device is null then update ge_private.users set device = v_device where id = u.id;
    elsif u.device <> v_device then perform ge_private.fail('other_device');
    end if;
    return ge_private.start_session(u.id);
end $$;

create or replace function ge_private.check_image(p_data text) returns void
language plpgsql as $$
begin
    if p_data !~ '^[A-Za-z0-9+/]+={0,2}$' or char_length(p_data) < 100 or char_length(p_data) > 200000
       or not (p_data like '/9j/%' or p_data like 'iVBOR%') then
        perform ge_private.fail('bad_image');
    end if;
end $$;

create or replace function ge_private.put_avatar(p_user int, p_data text) returns void
language plpgsql as $$
begin
    insert into ge_private.avatars(user_id, data) values (p_user, p_data)
    on conflict (user_id) do update set data = excluded.data;
    update ge_private.users set avatar_ver = floor(random() * 2000000000)::int + 1 where id = p_user;
    delete from ge_private.avatar_requests where user_id = p_user;
end $$;

create or replace function ge_private.drop_avatar(p_user int) returns void
language sql as $$
    delete from ge_private.avatars where user_id = p_user;
    delete from ge_private.avatar_requests where user_id = p_user;
    update ge_private.users set avatar_ver = 0 where id = p_user;
$$;

create or replace function ge_private.by_code(p jsonb) returns ge_private.users
language plpgsql as $$
declare u ge_private.users;
begin
    select * into u from ge_private.users where code = ge_private.num(p, 'code', 1, 999999999);
    if u.id is null then perform ge_private.fail('no_user'); end if;
    return u;
end $$;

create or replace function ge_private.staff_row(p_user int, p_full boolean) returns jsonb
language plpgsql stable as $$
declare
    u ge_private.users;
    v jsonb;
begin
    select * into u from ge_private.users where id = p_user;
    v := ge_private.card(u.id) || jsonb_build_object('bans', u.ban_count, 'banned', ge_private.ban_info(u.id) is not null,
        'slots', (select jsonb_agg(jsonb_build_object('name', coalesce(n.name, ''), 'status', coalesce(n.status, '')) order by g.i)
                    from generate_series(0, 3) as g(i)
                    left join ge_private.name_slots n on n.user_id = u.id and n.slot = g.i));
    if p_full then
        v := v || jsonb_build_object('email', u.email, 'ip', u.last_ip, 'coins', u.coins, 'gems', u.gems);
    end if;
    return v;
end $$;

create or replace function ge_private.rank_score(p_kind text, p_round int)
returns table(user_id int, score int) language sql stable as $$
    select u.id, (u.minutes + 2 * u.wins + 2 * u.points) - coalesce(b.base, 0)
      from ge_private.users u
      left join ge_private.rank_base b on b.kind = p_kind and b.round = p_round and b.user_id = u.id
$$;

create or replace function ge_private.rank_settle() returns void
language plpgsql as $$
declare
    r ge_private.rankings;
    t jsonb;
    w record;
    v_glow int;
begin
    for r in select * from ge_private.rankings where running and ends_at <= now() for update loop
        for w in select x.user_id, x.pos from (
                    select s.user_id, s.score, row_number() over (order by s.score desc, s.user_id) as pos
                      from ge_private.rank_score(r.kind, r.round) s) x
                  where x.pos <= 50 and x.score > 0 loop
            for t in select * from jsonb_array_elements(r.prizes) loop
                if w.pos between (t->>'from')::int and (t->>'to')::int then
                    v_glow := coalesce((t->>'glow')::int, 0);
                    update ge_private.users
                       set gems = gems + coalesce((t->>'gems')::int, 0),
                           coins = coins + coalesce((t->>'coins')::int, 0),
                           glow_until = case when v_glow > 0
                                             then greatest(coalesce(glow_until, now()), now()) + make_interval(days => v_glow)
                                             else glow_until end
                     where id = w.user_id;
                end if;
            end loop;
        end loop;
        update ge_private.rankings set running = false, settled = true where kind = r.kind;
    end loop;
end $$;

create or replace function ge_private.rank_json(p_me int, p_full boolean) returns jsonb
language plpgsql as $$
declare
    r ge_private.rankings;
    v jsonb := '[]';
    v_top jsonb;
    v_pos int;
    v_score int;
begin
    perform ge_private.rank_settle();
    for r in select * from ge_private.rankings order by kind loop
        select coalesce(jsonb_agg(jsonb_build_object('pos', x.pos, 'uid', u.id, 'name', u.name, 'role', u.role, 'avatarVer', u.avatar_ver,
                         'level', (u.minutes + 2 * u.wins + 2 * u.points) / 1000, 'score', x.score,
                         'glow', coalesce(u.glow_until > now(), false)) order by x.pos), '[]')
          into v_top from (
            select s.user_id, s.score, row_number() over (order by s.score desc, s.user_id) as pos
              from ge_private.rank_score(r.kind, r.round) s) x
          join ge_private.users u on u.id = x.user_id
         where x.pos <= 50;
        v_pos := 0; v_score := 0;
        select y.pos, y.score into v_pos, v_score from (
            select s.user_id, s.score, row_number() over (order by s.score desc, s.user_id) as pos
              from ge_private.rank_score(r.kind, r.round) s) y where y.user_id = p_me;
        v := v || jsonb_build_array(jsonb_build_object(
            'kind', r.kind, 'running', r.running, 'round', r.round, 'days', r.days, 'prizes', r.prizes,
            'left', case when r.running then greatest(0, extract(epoch from r.ends_at - now())::int) else 0 end,
            'top', v_top, 'myPos', coalesce(v_pos, 0), 'myScore', coalesce(v_score, 0)));
    end loop;
    return v;
end $$;

create or replace function ge_private.level_json(p_me int) returns jsonb
language plpgsql as $$
declare
    v_top jsonb;
    v_pos int := 0;
    v_score int := 0;
begin
    select coalesce(jsonb_agg(jsonb_build_object('pos', x.pos, 'uid', x.id, 'name', x.name, 'role', x.role, 'avatarVer', x.avatar_ver,
                     'level', x.score / 1000, 'score', x.score, 'glow', x.glow) order by x.pos), '[]')
      into v_top from (
        select u.id, u.name, u.role, u.avatar_ver, (u.minutes + 2 * u.wins + 2 * u.points) as score,
               coalesce(u.glow_until > now(), false) as glow,
               row_number() over (order by (u.minutes + 2 * u.wins + 2 * u.points) desc, u.id) as pos
          from ge_private.users u) x
     where x.pos <= 50;
    select y.pos, y.score into v_pos, v_score from (
        select u.id, (u.minutes + 2 * u.wins + 2 * u.points) as score,
               row_number() over (order by (u.minutes + 2 * u.wins + 2 * u.points) desc, u.id) as pos
          from ge_private.users u) y where y.id = p_me;
    return jsonb_build_object('kind', 'level', 'running', false, 'round', 0, 'days', 0, 'left', 0,
                              'myPos', coalesce(v_pos, 0), 'myScore', coalesce(v_score, 0), 'prizes', '[]'::jsonb, 'top', v_top);
end $$;

create or replace function ge_private.panel(me ge_private.users, p jsonb) returns jsonb
language plpgsql as $$
declare
    v_section text := ge_private.txt(p, 'section');
    v_search text := ge_private.txt(p, 'code');
    v_creator boolean := me.role = 'creator';
    v_admin boolean := me.role in ('admin', 'creator');
    v_code int;
    v_items jsonb := '[]';
    v_total int := 0;
    v_extra jsonb := '{}';
begin
    if me.role not in ('support', 'admin', 'creator') then perform ge_private.fail('denied'); end if;
    if v_search ~ '^[0-9]{1,9}$' then v_code := v_search::int; end if;

    if v_section = 'menu' then
        v_extra := jsonb_build_object(
            'names', (select count(*) from ge_private.name_slots where status = 'pending'),
            'avatars', (select count(*) from ge_private.avatar_requests),
            'banned', (select count(distinct user_id) from ge_private.bans where lifted_at is null and until_at > now()
                        and (v_creator or by_id = me.id)),
            'reports', case when v_creator then (select count(*) from ge_private.reports) else 0 end,
            'users', case when v_creator then (select count(*) from ge_private.users) else 0 end);
    elsif v_section = 'names' then
        select count(*) into v_total from ge_private.name_slots where status = 'pending';
        select coalesce(jsonb_agg(x), '[]') into v_items from (
            select jsonb_build_object('uid', u.id, 'code', u.code, 'who', u.name, 'slot', n.slot, 'name', n.name) as x
              from ge_private.name_slots n join ge_private.users u on u.id = n.user_id
             where n.status = 'pending' order by u.id, n.slot limit 50) t;
    elsif v_section = 'avatars' then
        select count(*) into v_total from ge_private.avatar_requests;
        select coalesce(jsonb_agg(x), '[]') into v_items from (
            select jsonb_build_object('uid', u.id, 'code', u.code, 'who', u.name, 'data', r.data) as x
              from ge_private.avatar_requests r join ge_private.users u on u.id = r.user_id
             order by r.created_at limit 8) t;
    elsif v_section = 'unban' then
        if not v_admin then perform ge_private.fail('denied'); end if;
        select count(*) into v_total from ge_private.bans b join ge_private.users u on u.id = b.user_id
         where b.lifted_at is null and b.until_at > now() and (v_creator or b.by_id = me.id)
           and (v_search = '' or u.code = v_code);
        select coalesce(jsonb_agg(x), '[]') into v_items from (
            select jsonb_build_object('id', b.id, 'uid', u.id, 'code', u.code, 'name', u.name, 'reason', b.reason, 'days', b.days,
                                      'who', coalesce(s.name, '---'),
                                      'left', ceil(extract(epoch from b.until_at - now()) / 86400)::int) as x
              from ge_private.bans b join ge_private.users u on u.id = b.user_id
              left join ge_private.users s on s.id = b.by_id
             where b.lifted_at is null and b.until_at > now() and (v_creator or b.by_id = me.id)
               and (v_search = '' or u.code = v_code)
             order by b.id desc limit 60) t;
    elsif v_section in ('inspect', 'clean') then
        if not v_admin then perform ge_private.fail('denied'); end if;
        select coalesce(jsonb_agg(ge_private.staff_row(id, v_creator)), '[]'), count(*) into v_items, v_total
          from ge_private.users where code = v_code;
    elsif v_section = 'users' then
        if not v_creator then perform ge_private.fail('denied'); end if;
        select count(*) into v_total from ge_private.users;
        select coalesce(jsonb_agg(ge_private.staff_row(t.id, true) || jsonb_build_object('online', t.seen_at > now() - interval '45 seconds') order by t.id desc), '[]') into v_items from (
            select id, seen_at from ge_private.users where v_search = '' or code = v_code order by id desc limit 60) t;
        v_extra := jsonb_build_object('online', (select count(*) from ge_private.users where seen_at > now() - interval '45 seconds'));
    elsif v_section = 'roles' then
        if not v_creator then perform ge_private.fail('denied'); end if;
        select coalesce(jsonb_agg(ge_private.card(id) order by role, id), '[]'), count(*) into v_items, v_total
          from ge_private.users where role in ('support', 'admin');
    elsif v_section = 'rank' then
        if not v_admin then perform ge_private.fail('denied'); end if;
        perform ge_private.rank_settle();
        v_extra := jsonb_build_object('rank', ge_private.rank_json(me.id, true));
    elsif v_section = 'reports' then
        if not v_creator then perform ge_private.fail('denied'); end if;
        select count(*) into v_total from ge_private.reports;
        select coalesce(jsonb_agg(x), '[]') into v_items from (
            select jsonb_build_object('id', r.id, 'who', w.name, 'name', t.name, 'code', t.code, 'reason', r.reason) as x
              from ge_private.reports r join ge_private.users w on w.id = r.who_id
              join ge_private.users t on t.id = r.target_id order by r.id desc limit 40) t;
    else
        perform ge_private.fail('invalid');
    end if;

    return jsonb_build_object('ok', true, 'panel', v_extra || jsonb_build_object('section', v_section, 'total', v_total, 'items', v_items));
end $$;

create or replace function ge_private.staff_action(me ge_private.users, p jsonb) returns jsonb
language plpgsql as $$
declare
    a text := ge_private.txt(p, 'action');
    v_creator boolean := me.role = 'creator';
    v_admin boolean := me.role in ('admin', 'creator');
    u ge_private.users;
    v_target int;
    v_days int;
    v_ban int;
    v_text text;
    v_role text;
    v_done jsonb := '{"ok":true}';
begin
    if me.role not in ('support', 'admin', 'creator') then perform ge_private.fail('denied'); end if;

    if a in ('p_name_ok', 'p_name_no') then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        update ge_private.name_slots set status = case when a = 'p_name_ok' then 'active' else 'rejected' end
         where user_id = v_target and slot = ge_private.num(p, 'slot', 0, 3) and status = 'pending'
           and name = ge_private.txt(p, 'name');
        if not found then perform ge_private.fail('changed'); end if;
        return v_done;
    elsif a in ('p_avatar_ok', 'p_avatar_no') then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        select data into v_text from ge_private.avatar_requests where user_id = v_target;
        if v_text is null then perform ge_private.fail('changed'); end if;
        if a = 'p_avatar_ok' then perform ge_private.put_avatar(v_target, v_text);
        else delete from ge_private.avatar_requests where user_id = v_target;
        end if;
        return v_done;
    end if;

    if not v_admin then perform ge_private.fail('denied'); end if;

    if a = 'p_ban' then
        u := ge_private.by_code(p);
        v_days := ge_private.num(p, 'days', 1, case when v_creator then 100000 else 90 end);
        v_text := ge_private.txt(p, 'reason');
        if char_length(v_text) < 2 or char_length(v_text) > 120 then perform ge_private.fail('invalid'); end if;
        if u.id = me.id or u.role = 'creator' or (not v_creator and u.role <> 'user') then perform ge_private.fail('protected'); end if;
        if ge_private.ban_info(u.id) is not null then perform ge_private.fail('already_banned'); end if;
        insert into ge_private.bans(user_id, by_id, reason, days, until_at)
        values (u.id, me.id, v_text, v_days, now() + make_interval(days => v_days)) returning id into v_ban;
        if v_creator and v_days > 700 and u.last_ip <> '' then
            insert into ge_private.ip_bans(ip, ban_id) values (u.last_ip, v_ban) on conflict do nothing;
        end if;
        update ge_private.users set ban_count = ban_count + 1 where id = u.id;
        perform ge_private.leave_all(u.id);
        return v_done;
    elsif a in ('p_rank_save', 'p_rank_start', 'p_rank_stop') then
        if not v_creator then perform ge_private.fail('denied'); end if;
        v_text := ge_private.txt(p, 'kind');
        if v_text not in ('monthly', 'seasonal') then perform ge_private.fail('invalid'); end if;
        perform ge_private.rank_settle();
        if a = 'p_rank_save' then
            update ge_private.rankings set days = ge_private.num(p, 'days', 1, 365),
                prizes = jsonb_build_array(
                    jsonb_build_object('from', 1, 'to', 1, 'gems', ge_private.num(p, 'g1', 0, 1000000), 'coins', ge_private.num(p, 'c1', 0, 100000000), 'glow', ge_private.num(p, 'l1', 0, 365)),
                    jsonb_build_object('from', 2, 'to', 2, 'gems', ge_private.num(p, 'g2', 0, 1000000), 'coins', ge_private.num(p, 'c2', 0, 100000000), 'glow', ge_private.num(p, 'l2', 0, 365)),
                    jsonb_build_object('from', 3, 'to', 3, 'gems', ge_private.num(p, 'g3', 0, 1000000), 'coins', ge_private.num(p, 'c3', 0, 100000000), 'glow', ge_private.num(p, 'l3', 0, 365)),
                    jsonb_build_object('from', 4, 'to', 10, 'gems', ge_private.num(p, 'g4', 0, 1000000), 'coins', ge_private.num(p, 'c4', 0, 100000000), 'glow', ge_private.num(p, 'l4', 0, 365)),
                    jsonb_build_object('from', 11, 'to', 50, 'gems', ge_private.num(p, 'g5', 0, 1000000), 'coins', ge_private.num(p, 'c5', 0, 100000000), 'glow', ge_private.num(p, 'l5', 0, 365)))
             where kind = v_text and not running;
            if not found then perform ge_private.fail('already_running'); end if;
        elsif a = 'p_rank_start' then
            if exists (select 1 from ge_private.rankings where kind = v_text and running) then perform ge_private.fail('already_running'); end if;
            update ge_private.rankings set round = round + 1, running = true, settled = false, started_at = now(),
                   ends_at = now() + make_interval(days => days) where kind = v_text;
            insert into ge_private.rank_base(kind, round, user_id, base)
            select v_text, (select round from ge_private.rankings where kind = v_text), id, minutes + 2 * wins + 2 * points
              from ge_private.users;
        else
            update ge_private.rankings set ends_at = now() where kind = v_text and running;
            perform ge_private.rank_settle();
        end if;
        return v_done;
    elsif a = 'p_unban' then
        update ge_private.bans set lifted_at = now()
         where id = ge_private.num(p, 'target', 1, 999999999) and lifted_at is null and (v_creator or by_id = me.id)
         returning id into v_ban;
        if v_ban is null then perform ge_private.fail('denied'); end if;
        delete from ge_private.ip_bans where ban_id = v_ban;
        return v_done;
    elsif a in ('p_clear_name', 'p_clear_avatar') then
        u := ge_private.by_code(p);
        if not v_creator and u.role <> 'user' then perform ge_private.fail('protected'); end if;
        if a = 'p_clear_name' then update ge_private.users set name = 'بدون نام' where id = u.id;
        else perform ge_private.drop_avatar(u.id);
        end if;
        return v_done;
    end if;

    if not v_creator then perform ge_private.fail('denied'); end if;

    if a = 'p_coins' then
        u := ge_private.by_code(p);
        v_days := ge_private.num(p, 'amount', -100000000, 100000000);
        if v_days = 0 then perform ge_private.fail('invalid'); end if;
        update ge_private.users set coins = greatest(0, least(1000000000, coins + v_days)) where id = u.id;
    elsif a = 'p_role' then
        u := ge_private.by_code(p);
        v_role := ge_private.txt(p, 'role');
        if v_role not in ('user', 'support', 'admin') then perform ge_private.fail('invalid'); end if;
        if u.role = 'creator' then perform ge_private.fail('protected'); end if;
        update ge_private.users set role = v_role where id = u.id;
    elsif a = 'p_edit' then
        select * into u from ge_private.users where id = ge_private.num(p, 'target', 1, 999999999);
        if u.id is null then perform ge_private.fail('no_user'); end if;
        v_text := ge_private.txt(p, 'name');
        v_role := ge_private.txt(p, 'role');
        if char_length(v_text) < 2 or char_length(v_text) > 20 then perform ge_private.fail('invalid'); end if;
        if u.role = 'creator' then v_role := 'creator';
        elsif v_role not in ('user', 'support', 'admin') then perform ge_private.fail('invalid');
        end if;
        v_days := ge_private.num(p, 'code', 1, 999999999);
        if exists (select 1 from ge_private.users where code = v_days and id <> u.id) then perform ge_private.fail('code_taken'); end if;
        update ge_private.users set name = v_text, role = v_role, code = v_days,
               games = ge_private.num(p, 'games', 0, 999999999), wins = ge_private.num(p, 'wins', 0, 999999999),
               minutes = ge_private.num(p, 'minutes', 0, 999999999), points = ge_private.num(p, 'points', 0, 999999999),
               coins = ge_private.num(p, 'coins', 0, 999999999), gems = ge_private.num(p, 'gems', 0, 999999999)
         where id = u.id;
    elsif a = 'p_slot_set' then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        v_days := ge_private.num(p, 'slot', 0, 3);
        v_text := ge_private.txt(p, 'name');
        if not exists (select 1 from ge_private.users where id = v_target) then perform ge_private.fail('no_user'); end if;
        if char_length(v_text) < 2 or char_length(v_text) > 60 then perform ge_private.fail('invalid'); end if;
        insert into ge_private.name_slots(user_id, slot, name, status) values (v_target, v_days, v_text, 'active')
        on conflict (user_id, slot) do update set name = excluded.name, status = 'active';
    elsif a = 'p_set_avatar' then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        if not exists (select 1 from ge_private.users where id = v_target) then perform ge_private.fail('no_user'); end if;
        perform ge_private.check_image(coalesce(p->>'data', ''));
        perform ge_private.put_avatar(v_target, p->>'data');
    elsif a = 'p_drop_avatar' then
        perform ge_private.drop_avatar(ge_private.num(p, 'target', 1, 999999999));
    elsif a = 'p_password' then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        v_text := coalesce(p->>'password', '');
        if char_length(v_text) < 6 or octet_length(v_text) > 72 then perform ge_private.fail('invalid'); end if;
        update ge_private.users set pass = extensions.crypt(v_text, extensions.gen_salt('bf', 8)), token = null, device = null
         where id = v_target and (role <> 'creator' or id = me.id);
        if not found then perform ge_private.fail('protected'); end if;
    elsif a = 'p_notice_add' then
        v_text := ge_private.txt(p, 'title');
        v_role := ge_private.txt(p, 'body');
        if char_length(v_text) < 2 or char_length(v_text) > 60 or char_length(v_role) < 2 or char_length(v_role) > 1500 then
            perform ge_private.fail('invalid');
        end if;
        insert into ge_private.notices(title, body) values (v_text, v_role);
    elsif a = 'p_notice_delete' then
        delete from ge_private.notices where id = ge_private.num(p, 'target', 1, 999999999);
    elsif a = 'p_report_close' then
        delete from ge_private.reports where id = ge_private.num(p, 'target', 1, 999999999);
    else
        perform ge_private.fail('invalid');
    end if;
    return v_done;
end $$;

create or replace function ge_private.user_action(me ge_private.users, p jsonb) returns jsonb
language plpgsql as $$
declare
    a text := ge_private.txt(p, 'action');
    v_name text := ge_private.txt(p, 'name');
    v_text text;
    v_lobby ge_private.lobbies;
    v_room int;
    v_owns boolean;
    v_target int;
    v_slot int;
    v_auto boolean;
    v_cost int;
    v_coins int;
    v_reasons text[] := array['توهین و بی‌احترامی', 'استفاده از الفاظ رکیک', 'تقلب در بازی', 'مزاحمت و آزار', 'تبلیغات ناخواسته', 'سایر موارد'];
begin
    select lobby_id into v_room from ge_private.players where user_id = me.id;
    v_owns := exists (select 1 from ge_private.lobbies where id = v_room and owner_id = me.id);

    if a in ('session', 'sync') then
        null;
    elsif a = 'change_password' then
        v_text := coalesce(p->>'new_password', '');
        if me.email <> lower(ge_private.txt(p, 'email')) or me.pass <> extensions.crypt(coalesce(p->>'password', ''), me.pass) then
            perform ge_private.fail('wrong_login');
        end if;
        if char_length(v_text) < 6 or octet_length(v_text) > 72 then perform ge_private.fail('invalid'); end if;
        update ge_private.users set pass = extensions.crypt(v_text, extensions.gen_salt('bf', 8)) where id = me.id;
    elsif a = 'rename' then
        if char_length(v_name) < 2 or char_length(v_name) > 20 then perform ge_private.fail('invalid'); end if;
        update ge_private.users set name = v_name, coins = coins - 150 where id = me.id and coins >= 150;
        if not found then perform ge_private.fail('no_coins'); end if;
    elsif a = 'name_request' then
        v_slot := ge_private.num(p, 'slot', 0, 3);
        if char_length(v_name) < 2 or char_length(v_name) > 60 then perform ge_private.fail('invalid'); end if;
        select name into v_text from ge_private.name_slots where user_id = me.id and slot = v_slot;
        if v_text is distinct from v_name then
            update ge_private.users set coins = coins - 100 where id = me.id and coins >= 100;
            if not found then perform ge_private.fail('no_coins'); end if;
        end if;
        select auto_approve_names into v_auto from ge_private.settings;
        insert into ge_private.name_slots(user_id, slot, name, status)
        values (me.id, v_slot, v_name, case when v_auto then 'active' else 'pending' end)
        on conflict (user_id, slot) do update set name = excluded.name, status = excluded.status;
    elsif a = 'create' then
        v_slot := ge_private.num(p, 'slot', 0, 3);
        v_text := ge_private.txt(p, 'lobby_password');
        select name into v_name from ge_private.name_slots where user_id = me.id and slot = v_slot and status = 'active';
        if not found then perform ge_private.fail('need_name'); end if;
        if v_text <> '' and (char_length(v_text) < 2 or char_length(v_text) > 10) then perform ge_private.fail('invalid'); end if;
        perform ge_private.leave_all(me.id);
        insert into ge_private.lobbies(name, code, pass, owner_id)
        values (v_name, '#L' || (1000 + floor(random() * 9000))::int, v_text, me.id) returning id into v_room;
        insert into ge_private.players(user_id, lobby_id) values (me.id, v_room);
    elsif a = 'join' then
        select * into v_lobby from ge_private.lobbies where id = ge_private.num(p, 'lobby', 1, 999999999) for update;
        if v_lobby.id is null then perform ge_private.fail('no_lobby'); end if;
        if v_room is distinct from v_lobby.id then
            if exists (select 1 from ge_private.blocks where owner_id = v_lobby.owner_id and blocked_id = me.id) then
                perform ge_private.fail('blocked');
            end if;
            if v_lobby.pass <> '' and v_lobby.pass <> ge_private.txt(p, 'lobby_password') then
                insert into ge_private.tries(ip) values ('join' || me.id);
                return jsonb_build_object('ok', false, 'code', 'wrong_password');
            end if;
            if (select count(*) from ge_private.players where lobby_id = v_lobby.id) >= 4 then perform ge_private.fail('full'); end if;
            perform ge_private.leave_all(me.id);
            insert into ge_private.players(user_id, lobby_id) values (me.id, v_lobby.id);
        end if;
    elsif a = 'leave' then
        perform ge_private.leave_all(me.id);
    elsif a in ('ready', 'mic', 'vote') then
        if v_room is null then perform ge_private.fail('no_lobby'); end if;
        if a = 'ready' then update ge_private.players set ready = not ready where user_id = me.id;
        elsif a = 'mic' then update ge_private.players set mic = not mic where user_id = me.id;
        else
            v_slot := case when ge_private.txt(p, 'value') = '1' then 1 else -1 end;
            update ge_private.players
               set vote = case when vote_at > now() and vote = v_slot then 0 else v_slot end,
                   vote_at = now() + interval '2.5 seconds'
             where user_id = me.id;
        end if;
    elsif a in ('kick', 'transfer', 'block') then
        if not v_owns then perform ge_private.fail('denied'); end if;
        v_target := ge_private.num(p, 'target', 1, 999999999);
        if v_target = me.id then perform ge_private.fail('invalid'); end if;
        if a = 'transfer' then
            if not exists (select 1 from ge_private.players where user_id = v_target and lobby_id = v_room) then
                perform ge_private.fail('invalid');
            end if;
            update ge_private.lobbies set owner_id = v_target where id = v_room;
        else
            if a = 'block' then
                insert into ge_private.blocks(owner_id, blocked_id) select me.id, id from ge_private.users where id = v_target
                on conflict do nothing;
            end if;
            delete from ge_private.players where user_id = v_target and lobby_id = v_room;
        end if;
    elsif a = 'block_add' then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        if v_target <> me.id then
            insert into ge_private.blocks(owner_id, blocked_id) select me.id, id from ge_private.users where id = v_target
            on conflict do nothing;
        end if;
    elsif a = 'unblock' then
        delete from ge_private.blocks where owner_id = me.id and blocked_id = ge_private.num(p, 'target', 1, 999999999);
    elsif a = 'report' then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        v_slot := ge_private.num(p, 'reason', 0, 5);
        if v_target = me.id or not exists (select 1 from ge_private.users where id = v_target) then perform ge_private.fail('invalid'); end if;
        if (select count(*) from ge_private.reports where who_id = me.id) < 20 then
            insert into ge_private.reports(who_id, target_id, reason) values (me.id, v_target, v_reasons[v_slot + 1]);
        end if;
    elsif a = 'start' then
        if not v_owns then perform ge_private.fail('denied'); end if;
        if (select count(*) from ge_private.players where lobby_id = v_room) < 4 then perform ge_private.fail('need_four'); end if;
        if exists (select 1 from ge_private.players where lobby_id = v_room and user_id <> me.id and not ready) then
            perform ge_private.fail('need_ready');
        end if;
    elsif a = 'card' then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        if ge_private.card(v_target) is null then perform ge_private.fail('no_user'); end if;
        return jsonb_build_object('ok', true, 'card', ge_private.card(v_target));
    elsif a = 'avatar' then
        v_target := ge_private.num(p, 'target', 1, 999999999);
        return jsonb_build_object('ok', true, 'avatar', (
            select jsonb_build_object('uid', u.id, 'ver', u.avatar_ver, 'data', coalesce(x.data, ''))
              from ge_private.users u left join ge_private.avatars x on x.user_id = u.id where u.id = v_target));
    elsif a = 'avatar_submit' then
        v_text := coalesce(p->>'data', '');
        perform ge_private.check_image(v_text);
        if me.role = 'user' then
            if not exists (select 1 from ge_private.avatar_requests where user_id = me.id) then
                if not me.avatar_free_used then
                    update ge_private.users set avatar_free_used = true where id = me.id;
                else
                    update ge_private.users set gems = gems - 500 where id = me.id and gems >= 500;
                    if not found then perform ge_private.fail('no_gems'); end if;
                end if;
            end if;
            insert into ge_private.avatar_requests(user_id, data) values (me.id, v_text)
            on conflict (user_id) do update set data = excluded.data, created_at = now();
        else
            perform ge_private.put_avatar(me.id, v_text);
        end if;
    elsif a = 'avatar_remove' then
        perform ge_private.drop_avatar(me.id);
    elsif a = 'ranking' then
        return jsonb_build_object('ok', true, 'rank', ge_private.rank_json(me.id, false), 'levels', ge_private.level_json(me.id));
    elsif a = 'shop_coins' then
        v_slot := ge_private.num(p, 'pack', 1, 3);
        v_cost := (array[20, 70, 125])[v_slot];
        v_coins := (array[40, 150, 450])[v_slot];
        update ge_private.users set gems = gems - v_cost, coins = coins + v_coins where id = me.id and gems >= v_cost;
        if not found then perform ge_private.fail('no_gems'); end if;
    elsif a = 'daily_claim' then
        update ge_private.users
           set coins = coins + (array[10, 10, 15, 15, 20, 25, 25])[daily_day % 7 + 1],
               daily_day = (daily_day + 1) % 7,
               daily_at = now()
         where id = me.id and (daily_at is null or daily_at <= now() - interval '24 hours');
        if not found then perform ge_private.fail('too_early'); end if;
    elsif a = 'notices' then
        perform ge_private.cleanup();
        return jsonb_build_object('ok', true, 'notices', coalesce((
            select jsonb_agg(jsonb_build_object('id', id, 'title', title, 'body', body,
                   'left', greatest(1, ceil(30 - extract(epoch from now() - created_at) / 86400)::int)) order by id desc)
              from ge_private.notices), '[]'::jsonb));
    elsif a in ('lobby_inspect', 'lobby_delete') then
        if me.role not in ('admin', 'creator') then perform ge_private.fail('denied'); end if;
        v_target := ge_private.num(p, 'lobby', 1, 999999999);
        if not exists (select 1 from ge_private.lobbies where id = v_target) then perform ge_private.fail('no_lobby'); end if;
        if a = 'lobby_inspect' then
            return jsonb_build_object('ok', true, 'inspected', ge_private.lobby_json(v_target));
        end if;
        delete from ge_private.lobbies where id = v_target;
    else
        perform ge_private.fail('invalid');
    end if;

    return ge_private.snapshot(me.id);
end $$;

create or replace function ge_private.srv_grant(p jsonb) returns jsonb
language plpgsql as $$
declare
    v_secret text;
    v_user int := ge_private.num(p, 'user', 1, 999999999);
    v_gems int := ge_private.num(p, 'gems', 1, 100000);
    v_token text := ge_private.txt(p, 'purchase');
    v_sku text := ge_private.txt(p, 'sku');
begin
    select server_secret into v_secret from ge_private.settings;
    if v_secret = '' or v_secret is distinct from coalesce(p->>'secret', '') then perform ge_private.fail('denied'); end if;
    if v_token = '' or char_length(v_token) > 300 then perform ge_private.fail('invalid'); end if;
    insert into ge_private.purchases(token, user_id, sku, gems) values (v_token, v_user, v_sku, v_gems)
    on conflict do nothing;
    if not found then return jsonb_build_object('ok', true, 'duplicate', true); end if;
    update ge_private.users set gems = gems + v_gems where id = v_user;
    return jsonb_build_object('ok', true);
end $$;

create table if not exists ge_private.settlements (
    ref text primary key,
    at timestamptz not null default now()
);
alter table ge_private.settlements enable row level security;

create or replace function ge_private.srv_settle(p jsonb) returns jsonb
language plpgsql as $$
declare
    v_secret text;
    v_item jsonb;
    v_ref text := coalesce(p->>'ref', '');
    v_coins int;
begin
    select server_secret into v_secret from ge_private.settings;
    if v_secret = '' or v_secret is distinct from coalesce(p->>'secret', '') then perform ge_private.fail('denied'); end if;
    if jsonb_typeof(p->'items') is distinct from 'array' or jsonb_array_length(p->'items') > 8 then perform ge_private.fail('invalid'); end if;
    if coalesce(p->>'check', 'false') = 'true' then
        for v_item in select * from jsonb_array_elements(p->'items') loop
            v_coins := coalesce((v_item->>'coins')::int, 0);
            if v_coins < 0 and not exists (select 1 from ge_private.users where id = (v_item->>'uid')::int and coins >= -v_coins) then
                return jsonb_build_object('ok', false, 'code', 'no_coins');
            end if;
        end loop;
    end if;
    if v_ref <> '' then
        delete from ge_private.settlements where at < now() - interval '3 days';
        insert into ge_private.settlements(ref) values (left(v_ref, 80)) on conflict do nothing;
        if not found then return jsonb_build_object('ok', true, 'duplicate', true); end if;
    end if;
    for v_item in select * from jsonb_array_elements(p->'items') loop
        update ge_private.users set
            coins = greatest(0, coins + greatest(-1000, least(1000, coalesce((v_item->>'coins')::int, 0)))),
            points = greatest(0, points + greatest(-100, least(100, coalesce((v_item->>'points')::int, 0)))),
            wins = wins + greatest(0, least(1, coalesce((v_item->>'wins')::int, 0))),
            games = games + greatest(0, least(1, coalesce((v_item->>'games')::int, 0))),
            minutes = minutes + greatest(0, least(600, coalesce((v_item->>'minutes')::int, 0)))
        where id = (v_item->>'uid')::int;
    end loop;
    return jsonb_build_object('ok', true);
end $$;

create or replace function public.ge_api(p jsonb) returns jsonb
language plpgsql security definer
set search_path = ge_private, extensions, pg_temp
as $$
declare
    a text := ge_private.txt(p, 'action');
    v_ip text := ge_private.client_ip();
    me ge_private.users;
    v_ban jsonb;
    v_code text;
    v_detail text;
begin
    if a in ('register', 'login', 'change_password') then
        delete from ge_private.tries where at < now() - interval '10 minutes';
        if (select count(*) from ge_private.tries where ip = v_ip) >= 40 then
            return jsonb_build_object('ok', false, 'code', 'too_many');
        end if;
        insert into ge_private.tries(ip) values (v_ip);
    end if;
    if a = 'join' and coalesce(p->>'lobby_password', '') <> '' then
        if (select count(*) from ge_private.tries t where t.ip = 'join' || (
                select id from ge_private.users where token = encode(extensions.digest(coalesce(p->>'token', ''), 'sha256'), 'hex'))
             and t.at > now() - interval '10 minutes') >= 15 then
            return jsonb_build_object('ok', false, 'code', 'too_many');
        end if;
    end if;

    begin
        if a in ('register', 'login') then return ge_private.auth_action(p); end if;
        if a = 'srv_grant' then return ge_private.srv_grant(p); end if;
        if a = 'srv_settle' then return ge_private.srv_settle(p); end if;

        select * into me from ge_private.users where token = encode(extensions.digest(coalesce(p->>'token', ''), 'sha256'), 'hex');
        if me.id is null or me.device is distinct from ge_private.txt(p, 'device') then perform ge_private.fail('bad_session'); end if;
        v_ban := ge_private.ban_info(me.id);
        if v_ban is not null then
            perform ge_private.leave_all(me.id);
            if a in ('create', 'join', 'start', 'ready', 'card', 'mic') then
                return jsonb_build_object('ok', false, 'code', 'banned', 'userCode', me.code) || v_ban;
            end if;
        end if;
        update ge_private.users set seen_at = now(), last_ip = case when v_ip = '' then last_ip else v_ip end where id = me.id;

        if a = 'panel' then return ge_private.panel(me, p); end if;
        if a like 'p\_%' then return ge_private.staff_action(me, p); end if;
        if v_ban is not null then
            return ge_private.user_action(me, p) || jsonb_build_object('playBan', true) || v_ban;
        end if;
        return ge_private.user_action(me, p);
    exception
        when sqlstate 'P0001' then
            get stacked diagnostics v_code = message_text, v_detail = pg_exception_detail;
            return jsonb_build_object('ok', false, 'code', v_code) || coalesce(nullif(v_detail, '')::jsonb, '{}'::jsonb);
        when unique_violation then
            return jsonb_build_object('ok', false, 'code', 'try_again');
    end;
end $$;

create or replace function ge_private.make_creator(p_email text) returns text
language plpgsql as $$
begin
    update ge_private.users set role = 'creator' where email = lower(btrim(p_email));
    if not found then return 'این ایمیل هنوز در بازی ثبت نام نکرده است'; end if;
    return 'انجام شد';
end $$;

revoke all on all functions in schema ge_private from public, anon, authenticated;
revoke all on all tables in schema ge_private from public, anon, authenticated;
revoke all on function public.ge_api(jsonb) from public;
grant execute on function public.ge_api(jsonb) to anon, authenticated;
notify pgrst, 'reload schema';

update ge_private.settings set auto_approve_names = true;
update ge_private.name_slots set status = 'active' where status = 'pending';
