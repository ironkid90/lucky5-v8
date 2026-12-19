# Track A analytics boundary

This first milestone adds a privacy-safe browser boundary before individual product events are wired into gameplay and back-office flows.

## Contract

- 'window.LUCKY5_ANALYTICS_ENABLED' is the kill switch. The boundary remains a no-op until it is explicitly true and a compatible PostHog adapter is present.
- 'distinct_id' is accepted only when it matches 'MemberProfileDto.UserId' as a GUID.
- 'identify' accepts only 'role' and 'agent_id' traits. The username, name, email, phone, date of birth, password, tokens, session identifiers, free-text reasons, and raw error text are rejected.
- Event properties are scalar, allow-listed by key shape, capped at 32 properties and 4 KiB. Exceptions emit only a context category.
- Analytics calls are wrapped so an SDK failure cannot block gameplay. Logout calls should invoke 'Lucky5Analytics.reset()'.

## Next Track A increments

The next PR should wire the audit event list at transaction commit points and add the server-side 'IProductAnalytics' no-op abstraction. The PostHog host and API key must come from deployment configuration, never source control. OTP delivery and the Track B RTP work remain separate changes.
