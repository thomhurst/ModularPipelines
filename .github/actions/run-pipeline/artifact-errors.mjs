// Only messages authored by these action scripts may reach action logs.
// SDK errors can contain signed storage URLs, including inside their causes.
export class ArtifactValidationError extends Error {}

export function artifactErrorMessage(error) {
  return error instanceof ArtifactValidationError
    ? error.message
    : 'GitHub artifact operation failed.';
}
