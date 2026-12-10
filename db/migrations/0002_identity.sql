-- 0002: platform users and (future) merchant memberships. Applied by the API's migration runner after 0001.
BEGIN;

CREATE TABLE users (
    id                  uuid PRIMARY KEY,
    email               text NOT NULL CHECK (email = lower(email) AND email LIKE '%_@_%'),
    display_name        text NOT NULL CHECK (length(btrim(display_name)) > 0),
    password_hash       text NOT NULL,
    totp_secret         text NULL,
    pending_totp_secret text NULL,
    is_active           boolean NOT NULL DEFAULT true,
    is_platform_admin   boolean NOT NULL DEFAULT false,
    created_at          timestamptz NOT NULL,
    last_login_at       timestamptz NULL
);
CREATE UNIQUE INDEX ux_users_email ON users (lower(email));

CREATE TABLE merchant_memberships (
    user_id     uuid NOT NULL REFERENCES users (id),
    merchant_id uuid NOT NULL REFERENCES merchants (id),
    role        text NOT NULL CHECK (role IN ('MerchantOwner', 'MerchantViewer')),
    PRIMARY KEY (user_id, merchant_id)
);

COMMIT;
