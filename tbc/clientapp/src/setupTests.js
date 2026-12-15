// jest-dom adds custom jest matchers for asserting on DOM nodes.
// allows you to do things like:
// expect(element).toHaveTextContent(/react/i)
// learn more: https://github.com/testing-library/jest-dom
import '@testing-library/jest-dom';
import { webcrypto } from 'crypto';

// CRA/Jest uses jsdom 16, which does not implement Web Crypto yet.
// Use Node's real implementation in tests; browser code remains unchanged.
Object.defineProperty(window, 'crypto', { configurable: true, value: webcrypto });
