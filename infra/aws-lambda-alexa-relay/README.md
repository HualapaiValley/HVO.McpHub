# AWS Lambda Alexa relay

This directory is reserved for infrastructure for the planned Alexa relay and its connection to `HVO.Gateway.Alexa`. Keep the public Alexa entry point scoped to the relay and require Alexa request signature validation before accepting commands.

Use IAM execution roles and managed secrets for the deployed relay. Exercise request handling with synthetic fixtures in CI.
