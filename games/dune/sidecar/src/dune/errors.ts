/** A request that could not be carried out (protocol v1 error code `game_error`). */
export class ActionError extends Error {}

/** An action this connector does not implement (protocol v1 error code `unsupported`). */
export class UnsupportedActionError extends ActionError {}

/** A request whose arguments are not valid (protocol v1 error code `invalid_args`). */
export class InvalidArgsError extends ActionError {}
